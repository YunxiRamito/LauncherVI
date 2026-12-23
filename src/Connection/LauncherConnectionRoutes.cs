using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace LauncherVI;

internal enum LauncherProbeState { Reachable, TimedOut, Unavailable, Unreachable }
internal readonly record struct LauncherProbeResult(LauncherProbeState State, int Milliseconds = 0, bool ReceivedResponse = false);
internal sealed record LauncherConnectionRoute(LauncherConnectionSource Source, string Label, Uri ProbeUri);
internal sealed record LauncherSiteRoute(LauncherSiteSource Source, string Label, Uri SiteOrigin, Uri AuthOrigin, Uri ProbeUri);

// The user's saved manual preference and the route resolved for this run are two different values:
// ManualSource only changes when the user picks a source by hand, EffectiveSource is what is in effect
// right now. Never write EffectiveSource back into the saved preference.
internal readonly record struct LauncherRouteDecision(
    LauncherConnectionSource ManualSource,
    LauncherConnectionSource EffectiveSource,
    bool Automatic,
    bool Measured);

internal readonly record struct LauncherSiteRouteDecision(
    LauncherSiteSource ManualSource,
    LauncherSiteSource EffectiveSource,
    bool Automatic,
    bool Measured);

internal static class LauncherConnectionRoutes
{
    // Same catalog object on both mirrors. HEAD does not consume the user's CC budget.
    private const string ProbePath = "FidelityFX/2.4.0/amd_fidelityfx_loader_dx12.dll";
    internal static readonly IReadOnlyList<LauncherConnectionRoute> All = Array.AsReadOnly(new[]
    {
        new LauncherConnectionRoute(LauncherConnectionSource.R2, "R2", new Uri(RepositoryDownloadRoutes.R2Root + ProbePath)),
        new LauncherConnectionRoute(LauncherConnectionSource.Cc, "CC", new Uri(RepositoryDownloadRoutes.CcRoot + ProbePath)),
    });

    internal static LauncherConnectionSource Select(LauncherConnectionSettings settings,
        IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult> results) =>
        Resolve(settings, results).EffectiveSource;

    internal static LauncherRouteDecision Resolve(LauncherConnectionSettings settings,
        IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult> results)
    {
        if (!settings.AutomaticSource)
            return new(settings.ManualSource, settings.ManualSource, false, false);

        bool Reachable(LauncherConnectionSource source) =>
            results.TryGetValue(source, out var probe) && probe.State == LauncherProbeState.Reachable && probe.Milliseconds >= 0;
        bool r2 = Reachable(LauncherConnectionSource.R2), cc = Reachable(LauncherConnectionSource.Cc);
        // HEAD checks availability only. Prefer the unlimited source unless a
        // transfer on this network demonstrated a meaningful advantage on CC.
        double r2Rate = RepositorySpeedMeter.Recent(false), ccRate = RepositorySpeedMeter.Recent(true);
        bool preferCc = cc && !r2 || (cc || results.Count == 0) && r2Rate > 0 && ccRate >= 2 * r2Rate;
        return new(settings.ManualSource, preferCc ? LauncherConnectionSource.Cc : LauncherConnectionSource.R2,
            true, r2 || cc || r2Rate > 0 || ccRate > 0);
    }

    internal static async Task<IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult>> ProbeAsync(
        LauncherConnectionSettings settings, CancellationToken cancellation)
    {
        using var client = new HttpClient(OnlineOperation.Guard(LauncherConnectionHttp.CreateHandler(settings, LauncherNetworkScope.Download)))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        using var edge = new HttpClient(OnlineOperation.Guard(LauncherConnectionHttp.CreateDirectHandler()))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return await ProbeAsync(client, All, 39184, TimeSpan.FromSeconds(5), cancellation, edge).ConfigureAwait(false);
    }

    internal static Task<IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult>> ProbeAsync(
        HttpClient client, TimeSpan totalTimeout, CancellationToken cancellation) =>
        ProbeAsync(client, All, 39184, totalTimeout, cancellation);

    internal static async Task<IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult>> ProbeAsync(
        HttpClient client, IReadOnlyList<LauncherConnectionRoute> routes, int expectedLength,
        TimeSpan totalTimeout, CancellationToken cancellation, HttpClient? edge = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(routes);
        if (routes.Count == 0 || expectedLength < 1 || totalTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(expectedLength));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(totalTimeout);
        var responses = await Task.WhenAll(routes.Select(async route => new KeyValuePair<LauncherConnectionSource, LauncherProbeResult>(
            route.Source, await ProbeOneAsync(route.Source == LauncherConnectionSource.Cc ? edge ?? client : client,
                route.ProbeUri, expectedLength, deadline.Token).ConfigureAwait(false)))).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return responses.ToDictionary();
    }

    private static async Task<LauncherProbeResult> ProbeOneAsync(HttpClient client, Uri uri, int expectedLength,
        CancellationToken cancellation)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, uri);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count != 0 ||
                response.Content.Headers.ContentLength != expectedLength)
                return new(LauncherProbeState.Unavailable);

            return new(LauncherProbeState.Reachable, Math.Max(1, (int)Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds)));
        }
        catch (OperationCanceledException) { return new(LauncherProbeState.TimedOut); }
        catch (HttpRequestException error) when (cancellation.IsCancellationRequested || error.InnerException is TimeoutException)
        { return new(LauncherProbeState.TimedOut); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or NotSupportedException)
        { return new(LauncherProbeState.Unavailable); }
    }
}

internal static class LauncherSiteRoutes
{
    private const int MaxProbePayloadBytes = 8 * 1024;

    internal static readonly IReadOnlyList<LauncherSiteRoute> All = Array.AsReadOnly(new[]
    {
        new LauncherSiteRoute(
            LauncherSiteSource.ViTop,
            "https://vi.ramirinko.top/",
            new Uri("https://vi.ramirinko.top"),
            new Uri("https://console.ramirinko.top"),
            new Uri("https://vi.ramirinko.top/api/traffic")),
        new LauncherSiteRoute(
            LauncherSiteSource.VixTop,
            "https://vix.ramirinko.top/",
            new Uri("https://vix.ramirinko.top"),
            new Uri("https://vix.ramirinko.top"),
            new Uri("https://vix.ramirinko.top/api/traffic")),
        new LauncherSiteRoute(
            LauncherSiteSource.ViCc,
            "https://vi.ramirinko.cc/",
            new Uri("https://vi.ramirinko.cc"),
            new Uri("https://vi.ramirinko.cc"),
            new Uri("https://vi.ramirinko.cc/api/traffic")),
        new LauncherSiteRoute(
            LauncherSiteSource.IpDirect,
            "IP直连",
            new Uri($"https://{LauncherConnectionHttp.DirectEdgeIpHost}"),
            // Never expose the IP as an authentication host. Direct mode returns no account routes.
            new Uri("https://vi.ramirinko.cc"),
            new Uri($"https://{LauncherConnectionHttp.DirectEdgeIpHost}/api/traffic")),
    });

    internal static LauncherSiteRoute Get(LauncherSiteSource source) =>
        All.FirstOrDefault(route => route.Source == source) ?? All[0];

    internal static bool IsOfficialSiteHost(string? host) =>
        string.Equals(host, "vi.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "vix.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "vi.ramirinko.cc", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, LauncherConnectionHttp.DirectEdgeIpHost, StringComparison.OrdinalIgnoreCase);

    internal static bool IsOfficialAuthHost(string? host) =>
        string.Equals(host, "console.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "console.vi.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "vix.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "vi.ramirinko.cc", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, LauncherConnectionHttp.DirectEdgeIpHost, StringComparison.OrdinalIgnoreCase);

    internal static LauncherSiteSource Select(LauncherConnectionSettings settings,
        IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> results) =>
        Resolve(settings, results).EffectiveSource;

    internal static LauncherSiteRouteDecision Resolve(LauncherConnectionSettings settings,
        IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> results)
    {
        if (!settings.AutomaticSiteSource)
            return new(settings.ManualSiteSource, settings.ManualSiteSource, false, false);

        // Automatic routing normally uses the three hostname-based routes. A direct-IP request
        // is the restricted last resort when every hostname has a confirmed transport failure.
        bool allowIpDirect = All.Where(route => route.Source != LauncherSiteSource.IpDirect)
            .All(route => IsUnreachable(results, route.Source));
        LauncherSiteSource best = settings.ManualSiteSource == LauncherSiteSource.IpDirect
            ? LauncherSiteSource.ViTop
            : settings.ManualSiteSource;
        int fastest = int.MaxValue;
        foreach (var route in All.Where(route => route.Source != LauncherSiteSource.IpDirect || allowIpDirect))
        {
            if (results.TryGetValue(route.Source, out var result) && result.State == LauncherProbeState.Reachable &&
                result.Milliseconds >= 0 && result.Milliseconds < fastest)
            {
                best = route.Source;
                fastest = result.Milliseconds;
            }
        }
        return new(settings.ManualSiteSource, best, true, fastest != int.MaxValue);
    }

    private static bool IsUnreachable(IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> results, LauncherSiteSource source) =>
        results.TryGetValue(source, out var result) &&
        result.State is LauncherProbeState.TimedOut or LauncherProbeState.Unreachable;

    // An HTTP error, a TLS rejection or an incomplete round does not prove loss of connectivity.
    internal static bool AllRoutesUnreachable(IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> results) =>
        All.All(route => IsUnreachable(results, route.Source));

    internal static IReadOnlyList<Uri> OrderedSiteOrigins(Uri? configuredPrimary = null)
    {
        if (configuredPrimary is not null && !IsOfficialSiteHost(configuredPrimary.Host))
            return [configuredPrimary];

        return OrderRoutes()
            .Select(route => route.SiteOrigin)
            .ToArray();
    }

    internal static IReadOnlyList<Uri> OrderedWorkshopOrigins(Uri primary, bool anonymousCatalog = false)
    {
        if (!IsOfficialSiteHost(primary.Host))
            return [primary];

        // Manual hostname routes can have an IP in their tail. Only the anonymous catalog
        // may use it, and only when the current route decision explicitly selected it.
        var snapshot = LauncherConnectionRuntime.SiteRouting;
        bool allowIp = anonymousCatalog && snapshot.Decision.EffectiveSource == LauncherSiteSource.IpDirect;
        return OrderRoutes(snapshot)
            .Where(route => allowIp || route.Source != LauncherSiteSource.IpDirect)
            .Select(route => route.SiteOrigin)
            .ToArray();
    }

    internal static IReadOnlyList<Uri> OrderedAuthOrigins(Uri? configuredPrimary = null, Uri? active = null)
    {
        var snapshot = LauncherConnectionRuntime.SiteRouting;
        if (snapshot.Decision.EffectiveSource == LauncherSiteSource.IpDirect) return [];
        if (configuredPrimary is not null && !IsOfficialAuthHost(configuredPrimary.Host))
            return [configuredPrimary];

        var origins = OrderRoutes(snapshot).Where(route => route.Source != LauncherSiteSource.IpDirect)
            .Select(route => route.AuthOrigin).ToList();
        // Keep code exchange, refresh, preferences and revocation on the same gateway.
        // A previous success on TOP cannot override an explicit or measured CC route.
        if (UsesCcBrowser(origins[0])) return [origins[0]];
        if (snapshot.Decision.Automatic && active is not null)
        {
            // A successful CC exchange may precede the first probe or follow a failed TOP login.
            if (UsesCcBrowser(active)) return [Get(LauncherSiteSource.ViCc).AuthOrigin];
            int index = origins.IndexOf(active);
            if (snapshot.Results.Count == 0 && index > 0)
                (origins[0], origins[index]) = (origins[index], origins[0]);
        }
        return origins;
    }

    internal static bool UsesCcBrowser(Uri origin) =>
        origin == Get(LauncherSiteSource.ViCc).AuthOrigin;

    internal static async Task<bool> CheckCcSignInAsync(HttpClient client, CancellationToken cancellation)
    {
        var cc = Get(LauncherSiteSource.ViCc).AuthOrigin;
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(cc, "/api/launcher/auth/capabilities"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            response.Content.Headers.ContentLength > MaxProbePayloadBytes)
            return false;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        byte[] buffer = new byte[MaxProbePayloadBytes + 1];
        int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellation).ConfigureAwait(false);
        if (count == 0 || count > MaxProbePayloadBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
            var root = document.RootElement;
            string expected = cc.GetLeftPart(UriPartial.Authority);
            bool Matches(string key) => root.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);
            return root.ValueKind == JsonValueKind.Object && Matches("loginOrigin") && Matches("authorizationOrigin");
        }
        catch (JsonException) { return false; }
    }

    private static IReadOnlyList<LauncherSiteRoute> OrderRoutes(LauncherConnectionRuntime.SiteSnapshot? snapshot = null)
    {
        var (decision, probes) = snapshot ?? LauncherConnectionRuntime.SiteRouting;
        var ordered = new List<LauncherSiteRoute>(All.Count) { Get(decision.EffectiveSource) };
        // Do not append a restricted IP fallback behind the hostname routes before it qualifies.
        var remaining = All.Where(route => route.Source != decision.EffectiveSource &&
                (!decision.Automatic || route.Source != LauncherSiteSource.IpDirect))
            .OrderBy(route => probes.TryGetValue(route.Source, out var result) && result.State == LauncherProbeState.Reachable
                ? result.Milliseconds
                : int.MaxValue);
        ordered.AddRange(remaining);
        return ordered;
    }

    internal static async Task<IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult>> ProbeAsync(
        LauncherConnectionSettings settings, CancellationToken cancellation)
    {
        using var client = new HttpClient(LauncherConnectionHttp.CreateHandler(settings, LauncherNetworkScope.PublicWebsite))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return await ProbeAsync(client, All, TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult>> ProbeAsync(
        HttpClient client, IReadOnlyList<LauncherSiteRoute> routes, TimeSpan totalTimeout, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(routes);
        if (routes.Count == 0 || totalTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(routes));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(totalTimeout);
        var responses = await Task.WhenAll(routes.Select(async route => new KeyValuePair<LauncherSiteSource, LauncherProbeResult>(
            route.Source, await ProbeOneAsync(client, route.ProbeUri, deadline.Token).ConfigureAwait(false)))).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return responses.ToDictionary();
    }

    private static async Task<LauncherProbeResult> ProbeOneAsync(HttpClient client, Uri uri, CancellationToken cancellation)
    {
        long start = Stopwatch.GetTimestamp();
        bool receivedResponse = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            receivedResponse = true;
            if (response.StatusCode != HttpStatusCode.OK ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                response.Content.Headers.ContentLength is long size && size > MaxProbePayloadBytes)
                return new(LauncherProbeState.Unavailable, ReceivedResponse: true);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            byte[] buffer = new byte[MaxProbePayloadBytes + 1];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellation).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
            if (total == 0 || total > MaxProbePayloadBytes)
                return new(LauncherProbeState.Unavailable, ReceivedResponse: true);

            using var doc = JsonDocument.Parse(buffer.AsMemory(0, total));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("online", out var onlineEl) || onlineEl.ValueKind != JsonValueKind.Number ||
                !onlineEl.TryGetInt32(out int online) || online < 0 ||
                !doc.RootElement.TryGetProperty("totalVisits", out var visitsEl) || visitsEl.ValueKind != JsonValueKind.Number ||
                !visitsEl.TryGetInt64(out long visits) || visits < 0)
                return new(LauncherProbeState.Unavailable, ReceivedResponse: true);

            return new(LauncherProbeState.Reachable, Math.Max(1, (int)Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds)), true);
        }
        // Once HTTP headers arrived, even a stalled or malformed body proves a connection.
        catch (Exception error) when (receivedResponse && error is OperationCanceledException or TimeoutException or
            HttpRequestException or IOException or JsonException or SocketException or InvalidOperationException or NotSupportedException)
        { return new(LauncherProbeState.Unavailable, ReceivedResponse: true); }
        // ProbeAsync throws after the round when the caller cancelled it. Only a real deadline
        // or transport timeout may qualify a hostname for automatic IP fallback.
        catch (OperationCanceledException error)
        {
            return new(cancellation.IsCancellationRequested || error.InnerException is TimeoutException
                ? LauncherProbeState.TimedOut : LauncherProbeState.Unavailable);
        }
        catch (TimeoutException) { return new(LauncherProbeState.TimedOut); }
        catch (SocketException error) { return SocketFailure(error); }
        catch (HttpRequestException error)
        {
            if (error.StatusCode is not null)
                return new(LauncherProbeState.Unavailable, ReceivedResponse: true);
            if (error.HttpRequestError == HttpRequestError.SecureConnectionError)
            {
                // SslStream can wrap a transport reset in IOException. Never unwrap through
                // authentication failures, cancellations or other inconclusive TLS errors.
                Exception? cause = error.InnerException;
                while (cause is IOException)
                    cause = cause.InnerException;
                return new(cause is SocketException { SocketErrorCode: SocketError.ConnectionReset }
                    ? LauncherProbeState.Unreachable : LauncherProbeState.Unavailable);
            }
            if (error.InnerException is TimeoutException)
                return new(LauncherProbeState.TimedOut);
            if (error.InnerException is SocketException socket)
                return SocketFailure(socket);
            if (error.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
                return new(LauncherProbeState.Unreachable);
            return new(LauncherProbeState.Unavailable);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or NotSupportedException or JsonException
            or System.Security.Authentication.AuthenticationException)
        { return new(LauncherProbeState.Unavailable); }
    }

    private static LauncherProbeResult SocketFailure(SocketException error) => new(error.SocketErrorCode switch
    {
        SocketError.TimedOut => LauncherProbeState.TimedOut,
        SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NoRecovery or
            SocketError.ConnectionRefused or SocketError.NetworkDown or SocketError.NetworkUnreachable or
            SocketError.HostDown or SocketError.HostUnreachable => LauncherProbeState.Unreachable,
        _ => LauncherProbeState.Unavailable
    });
}
