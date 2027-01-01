using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using LauncherVI;
using LauncherVI.Engine;

string workspace = Path.GetFullPath(Environment.CurrentDirectory);
while (!File.Exists(Path.Combine(workspace, "LauncherVI.csproj")))
{
    var parent = Directory.GetParent(workspace) ?? throw new InvalidOperationException("Launch checks from the launcher project workspace.");
    workspace = parent.FullName;
}
int passed = 0;
if (args.Length == 0 || args is ["--catalog-transfer"]) await CatalogTransferChecks.RunAsync(Check);
if (args is ["--catalog-transfer"]) return;
await RefreshChecks.RunAsync(Check);
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + name);
    passed++;
    Console.WriteLine("PASS: " + name);
}

Check(LauncherPaths.ExternalWebUrl(" HTTPS://EXAMPLE.ORG/a b?q=1#more ") == "https://example.org/a%20b?q=1#more" &&
      LauncherPaths.ExternalWebUrl("http://example.org") == "http://example.org/", "Open only the normalized web URL");
foreach (var target in new string?[] { null, " ", "search-ms:query", "ms-settings:privacy", "mailto:a@example.org",
             "file:///C:/sample.txt", @"C:\sample.txt", @"\\host\share", "relative.txt", "//example.org/path",
             "https://user@example.org", "https://example.org/\nnext", @"https:\\example.org", "https://" })
    Check(LauncherPaths.ExternalWebUrl(target) is null, $"Reject non-web or ambiguous target: {System.Text.Json.JsonSerializer.Serialize(target)}");

{
    const string link = "https://example.org/新闻?q=发布#详情";
    var timeline = new[] { "ms-settings:privacy", link, "https://example.org/" + new string('x', 500) }
        .Select(url => new { title = "新闻", url });
    var dataJson = System.Text.Json.JsonSerializer.SerializeToElement(new { timeline });
    var events = LauncherDashboardCardsClient.Parse(dataJson, "zh-Hant", 10).Timeline;
    Check(events.Count == 3 && events[0].Title is "新闻" or "新聞" && events[0].Url == null && events[2].Url == null &&
          events[1].Url == new Uri(link).AbsoluteUri, "Keep events without linking invalid, translated or truncated URLs");
    Check(new LauncherDashboardEvent("Cached", null, @"C:\sample.txt").Url == null, "Cached cards use the same web policy");
}

foreach (string broken in new[] { "account", "refresh", "presence", "warning" })
{
    int faults = 0;
    using var modules = new ModuleManager(_ => faults++);
    var transitions = new OnlineTransitions();
    var calls = new List<string>();
    void Record(string part)
    {
        calls.Add(part);
        if (broken == part) throw new InvalidOperationException();
    }
    transitions.Apply(modules, new(OnlineMode.Offline, true, false, []), () => { }, () => { }, () => { }, () => { });
    void Notify(long version) => transitions.Apply(modules,
        new OnlineStatusSnapshot(OnlineMode.Normal, false, false, []) { AccountRouteVersion = version },
        () => Record("account"), () => Record("refresh"), () => Record("presence"), () => Record("warning"));
    Notify(1);
    Notify(1);
    modules.Dispose();
    Notify(2);
    Check(faults == 1 && calls.SequenceEqual(["account", "refresh", "presence", "warning"]),
        "online transition isolates " + broken + " and ignores queued work after close");
}

using (var modules = new ModuleManager(_ => { }))
using (var release = new ManualResetEventSlim())
{
    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int updates = 0;
    var recheck = new OnlineRecheck(() => new(OnlineMode.Normal, false, false, []),
        () => default, _ => { }, _ => true, async token =>
        {
            using var signal = token.Register(() => cancelled.TrySetResult());
            await cancelled.Task;
        });
    var pending = recheck.RunAsync(modules, true, () => { }, () => updates++, () => Task.CompletedTask);
    using var block = modules.Core.Token.Register(() => release.Wait(TimeSpan.FromSeconds(8)));
    modules.RequestStop();
    try
    {
        Check(await Task.WhenAny(pending, Task.Delay(2500)) == pending && !recheck.Busy && updates == 0,
            "connection recheck stops while Core callback is blocked");
    }
    finally { release.Set(); }
    await modules.Cancellation.WaitAsync(TimeSpan.FromSeconds(3));
    await pending;
}

foreach (string outcome in new[] { "ok", "network", "close", "preferences", "probe" })
{
    int faults = 0, calls = 0, updates = 0;
    using var modules = new ModuleManager(_ => faults++);
    using var connection = new CancellationTokenSource();
    bool manual = true;
    var gate = new TaskCompletionSource();
    var recheck = new OnlineRecheck(() => new(manual ? OnlineMode.Offline : OnlineMode.Normal, manual, false, []),
        () => connection.Token, value => manual = value, force => force || !manual, _ => { calls++; return gate.Task; });
    Task Run(bool click) => modules.Connection.RunAsync("check", () =>
        recheck.RunAsync(modules, click, () => { }, () =>
        {
            if (outcome == "preferences") throw new InvalidOperationException();
        }, () => { updates++; return Task.CompletedTask; }));
    await Run(false);
    var pending = Run(true);
    await Run(false);
    Check(calls == 1 && recheck.Busy && !manual && !recheck.StayOffline(), "single reconnect " + outcome);
    if (outcome == "network") connection.Cancel();
    if (outcome == "close") modules.Dispose();
    if (outcome == "probe") gate.SetException(new IOException());
    else gate.SetResult();
    await pending;
    Check(!recheck.Busy && faults == (outcome is "preferences" or "probe" ? 1 : 0) &&
        updates == (outcome is "ok" or "preferences" ? 1 : 0), "reconnect completion " + outcome);
}

string data = Path.Combine(Path.GetTempPath(), $"connection-check-{Guid.NewGuid():N}");
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", data);
Environment.SetEnvironmentVariable("LAUNCHER_CONNECTION_DIR", null);
{
    var shared = new OnlineStatusTracker(TimeProvider.System);
    var separate = new OnlineStatusTracker(TimeProvider.System);
    var left = new WindowNetwork(shared, () => shared.Current);
    using var presenceHost = new ModuleManager(_ => { });
    var response = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    int posts = 0, ranks = 0;
    var counts = new List<int?>();
    var presence = new PresenceRefresh(() => new Uri("https://test.invalid"), "test",
        new(System.Text.Json.JsonSerializerDefaults.Web), async (request, limit, token) =>
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            Check(request.Method == HttpMethod.Post && limit == 2048 &&
                body.Contains("pageId") && body.Contains("false"), "anonymous bounded heartbeat");
            return ++posts switch
            {
                1 => throw new HttpRequestException("denied", null, HttpStatusCode.Forbidden),
                2 => """{"online":-1}"""u8.ToArray(),
                _ => await response.Task
            };
        }, (uri, limit, _) =>
        {
            Check(limit == 2048 && uri.Query == "?scope=combined", "public presence fallback");
            return Task.FromResult("""{"online":17}"""u8.ToArray());
        });
    Task Sample() => presence.RunAsync(left, presenceHost.Connection, true, () => ranks++, counts.Add);
    await Sample();
    await Sample();
    Check(counts.SequenceEqual(new int?[] { 17, null }), "presence rejects negative count");
    var pendingPresence = Sample();
    await Sample();
    presenceHost.RequestStop();
    response.SetResult("""{"online":18}"""u8.ToArray());
    await pendingPresence;
    Check(posts == 3 && ranks == 3 && counts.Count == 2, "presence ignores reentry and late response");
    var right = new WindowNetwork(shared, () => shared.Current);
    var other = new WindowNetwork(separate, () => separate.Current);
    using var firstWindow = new ModuleManager(_ => { });
    using var secondWindow = new ModuleManager(_ => { });
    int firstCalls = 0, secondCalls = 0;
    left.Subscribe(firstWindow.Connection, () => firstCalls++);
    right.Subscribe(secondWindow.Connection, () => secondCalls++);
    shared.SetManualOffline(true);
    Check(firstCalls == 1 && secondCalls == 1 && left.ManualOffline && !other.ManualOffline,
        "shared connection reaches both windows only");
    firstWindow.Dispose();
    shared.SetManualOffline(false);
    Check(firstCalls == 1 && secondCalls == 2 && !right.ManualOffline, "closing one window preserves peer");
    secondWindow.Dispose();
    shared.SetManualOffline(true);
    Check(secondCalls == 2, "last window detached");
}


if (args is ["--settings-commit"])
{
    try
    {
        var first = LauncherConnectionSettings.Defaults;
        var second = first with { ManualSource = LauncherConnectionSource.Cc, AutomaticSource = false };
        var third = second with { ProxyPort = 8191 };
        string live = Path.Combine(data, "connection.json"), backup = live + ".bak";
        Check(LauncherConnectionFile.Save(first) && LauncherConnectionFile.Save(second), "seed two connection revisions");
        string before = File.ReadAllText(live), previous = File.ReadAllText(backup);
        Check(LauncherConnectionFile.MatchesSavedFile(second) && !LauncherConnectionFile.MatchesSavedFile(first),
            "CC converter matches the current file only");
        LauncherConnectionRuntime.Reload();
        Check(LauncherConnectionRuntime.Settings == second && File.ReadAllText(backup) == previous,
            "a GUI reload never advances the backup");
        using (File.Open(live, FileMode.Open, FileAccess.Read, FileShare.Read))
            Check(!LauncherConnectionRuntime.ApplyVerified(third) && LauncherConnectionRuntime.Settings == second,
                "a rejected tool write cannot change the active proxy");
        Check(File.ReadAllText(live) == before && File.ReadAllText(backup) == previous,
            "a failed replacement preserves both connection revisions");
        using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
            Check(LauncherConnectionRuntime.ApplyVerified(third) && LauncherConnectionRuntime.Settings == third &&
                LauncherConnectionFile.MatchesSavedFile(third) &&
                File.ReadAllText(backup) == previous, "a locked backup cannot reject the live write");
        File.Delete(live);
        Check(!LauncherConnectionFile.MatchesSavedFile(first) && LauncherConnectionFile.Load() == first,
            "a fallback cannot verify a missing live file");
        Check(LauncherConnectionFile.Save(second) && File.ReadAllText(backup) == previous,
            "recreating the live file keeps the last good backup");
        Check(!Directory.EnumerateFiles(data, "*.tmp").Any(), "no pending connection writes");
    }
    finally
    {
        if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
    }
    return;
}
if (args is ["--parallel-download"])
{
    try
    {
        await ParallelDownloadChecks.RunAsync(Check, data);
        Console.WriteLine($"Parallel download: {passed} passed");
    }
    finally
    {
        if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
    }
    return;
}
var defaults = LauncherConnectionSettings.Defaults;
Check(defaults.ManualSource == LauncherConnectionSource.R2 && defaults.AutomaticSource &&
      defaults.ManualSiteSource == LauncherSiteSource.ViTop && defaults.AutomaticSiteSource &&
      defaults.ProxyMode == LauncherProxyMode.System && defaults.ProxyDownloads && !defaults.ProxyWebsite,
    "Defaults enable automatic route selection for both connection and download sources and system proxy for downloads while keeping website direct");
Check(defaults.ProxyFor(LauncherNetworkScope.Download) == (LauncherProxyMode.System, null) &&
      defaults.ProxyFor(LauncherNetworkScope.PublicWebsite) == (LauncherProxyMode.Disabled, null),
    "Default system proxy applies to downloads while keeping public website direct");
Check((defaults with { ProxyMode = LauncherProxyMode.Disabled }).ProxyFor(LauncherNetworkScope.Download) == (LauncherProxyMode.Disabled, null),
    "Proxy disabled forces a direct download route");
var system = defaults with { ProxyMode = LauncherProxyMode.System, ProxyDownloads = false, ProxyWebsite = true };
Check(system.ProxyFor(LauncherNetworkScope.PublicWebsite).Mode == LauncherProxyMode.System &&
      system.ProxyFor(LauncherNetworkScope.Download).Mode == LauncherProxyMode.Disabled, "System proxy applies only to explicitly enabled scopes");
var custom = defaults with { ProxyMode = LauncherProxyMode.Custom, ProxyDownloads = false, ProxyWebsite = true,
    ProxyProtocol = LauncherProxyProtocol.Socks5, ProxyHost = "[::1]", ProxyPort = 1080 };
var customWebsite = custom.ProxyFor(LauncherNetworkScope.PublicWebsite);
Check(customWebsite.Mode == LauncherProxyMode.Custom && customWebsite.Address?.Scheme == "socks5" && customWebsite.Address.Host == "[::1]" && customWebsite.Address.Port == 1080 &&
      custom.ProxyFor(LauncherNetworkScope.Download).Mode == LauncherProxyMode.Disabled, "Custom SOCKS5 proxy and independent effective switches");
Check(LauncherConnectionSettings.TryNormalizeHost("  EXAMPLE.org ", out var host) && host == "example.org", "Normalize DNS hosts");
Check(!LauncherConnectionSettings.TryNormalizeHost("user:pass@example.org", out _) &&
      !LauncherConnectionSettings.TryNormalizeHost("https://example.org", out _) &&
      !LauncherConnectionSettings.TryNormalizeHost("2001:db8::1%eth0", out _), "Reject URL, credential and scoped-IPv6 proxy host injection");
Check(LauncherConnectionSettings.TryParsePort("65535", out int maximum) && maximum == 65535 &&
      !LauncherConnectionSettings.TryParsePort("65536", out _) && !LauncherConnectionSettings.TryParsePort("7890/path", out _), "Validate proxy ports strictly");

Check(LauncherConnectionRoutes.All.Count == 2 &&
      LauncherConnectionRoutes.All[0].ProbeUri.Host == "dl.ramirinko.top" &&
      LauncherConnectionRoutes.All[1].ProbeUri.Host == LauncherConnectionHttp.DirectEdgeIpHost &&
      LauncherConnectionRoutes.All[1].ProbeUri.AbsolutePath.EndsWith(LauncherConnectionRoutes.All[0].ProbeUri.AbsolutePath),
    "Repository probes check a common object via R2 and the direct CC edge");
byte[] fixture = { 10, 20, 30, 40, 50, 60 };
using var fakeHttp = new HttpClient(new FixtureHandler(fixture)) { Timeout = Timeout.InfiniteTimeSpan };
LauncherConnectionRoute[] Routes(string a, string b) =>
[
    new(LauncherConnectionSource.R2, "R2", new Uri("https://fixture.test/" + a)),
    new(LauncherConnectionSource.Cc, "CC", new Uri("https://fixture.test/" + b))
];
var routes = Routes("direct", "mirror");
var samples = await LauncherConnectionRoutes.ProbeAsync(fakeHttp, routes, fixture.Length, TimeSpan.FromMilliseconds(400), CancellationToken.None);
Check(samples.Count == 2 && samples.Values.All(x => x.State == LauncherProbeState.Reachable), "HEAD probes validate both object lengths");
var invalidRoutes = await LauncherConnectionRoutes.ProbeAsync(fakeHttp, Routes("bad-hash", "redirect"), fixture.Length, TimeSpan.FromMilliseconds(400), default);
Check(invalidRoutes.Values.All(x => x.State == LauncherProbeState.Unavailable), "Reject wrong sizes and redirects");
var slowRoutes = await LauncherConnectionRoutes.ProbeAsync(fakeHttp, Routes("slow", "mirror"), fixture.Length, TimeSpan.FromMilliseconds(140), default);
Check(slowRoutes[LauncherConnectionSource.R2].State == LauncherProbeState.TimedOut &&
      LauncherConnectionRoutes.Select(defaults, slowRoutes) == LauncherConnectionSource.Cc, "Select CC when R2 times out");
Check(LauncherConnectionRoutes.Select(defaults with { ManualSource = LauncherConnectionSource.Cc }, invalidRoutes) == LauncherConnectionSource.R2,
    "Automatic routing defaults to unlimited R2 when probes are unavailable");
Check(LauncherConnectionRoutes.Select(defaults with { AutomaticSource = false }, slowRoutes) == LauncherConnectionSource.R2,
    "Manual source remains selected when automatic mode is disabled");
using var canceled = new CancellationTokenSource();
canceled.Cancel();
bool cancellationRespected = false;
try { await LauncherConnectionRoutes.ProbeAsync(fakeHttp, routes, fixture.Length, TimeSpan.FromSeconds(1), canceled.Token); }
catch (OperationCanceledException) { cancellationRespected = true; }
Check(cancellationRespected, "Honor cancellation without publishing a stale probe result");

var original = new Uri("https://dl.ramirinko.top/files/a%20b.zip");
using (var guests = new HttpClient(new GuestQuotaHandler()))
{
    var quota = await RepositoryDownloadRoutes.ReadQuotaAsync(guests, default);
    Check(quota.LimitBytes == 1_500_000_000 && quota.UsedBytes == 1_600_000_000 && quota.RemainingBytes == 0,
        "Guest sees actual IP usage after sign-out even when above the lower limit");
    bool blocked = false;
    try { await RepositoryDownloadRoutes.ResolveCcAsync(guests, original, 1, 0, false, default); }
    catch (RepositoryMirrorQuotaException) { blocked = true; }
    Check(blocked, "Exhausted guest budget prevents GET and ticket requests");
    Check(await RepositoryDownloadRoutes.ResolveCcAsync(guests, original, 1, 0, true, default) == original,
        "Exhausted guest budget selects R2 in automatic mode");
}
var ccUri = await RepositoryDownloadRoutes.ResolveCcAsync(fakeHttp, original, 6, 0, false, default);
Check(ccUri.AbsoluteUri == RepositoryDownloadRoutes.CcRoot + "files/a%20b.zip", "Exact remaining bytes fit on CC");
Check(await RepositoryDownloadRoutes.ResolveCcAsync(fakeHttp, original, 0, 2, false, default) == ccUri,
    "Unknown length uses HEAD and deducts the resumable part");
bool denied = false;
try { await RepositoryDownloadRoutes.ResolveCcAsync(fakeHttp, original, 7, 0, false, default); }
catch (RepositoryMirrorQuotaException) { denied = true; }
Check(denied, "Manual CC refuses an oversized request before GET");
Check(await RepositoryDownloadRoutes.ResolveCcAsync(fakeHttp, original, 7, 0, true, default) == original,
    "Automatic route uses R2 if the CC budget is insufficient");
var foreign = new Uri("https://example.org/files/a.zip");
Check(await RepositoryDownloadRoutes.ResolveCcAsync(fakeHttp, foreign, 5, 0, false, default) == foreign, "Unrelated URLs never enter CC routing");
using (var get = new HttpRequestMessage(HttpMethod.Get, ccUri))
{
    await RepositoryDownloadRoutes.AttachTicketAsync(fakeHttp, get, default);
    Check(get.Headers.Contains("X-Repository-Ticket") && get.RequestUri == ccUri, "Use ticket header on the exact object without changing its URL");
}
using (var get = new HttpRequestMessage(HttpMethod.Get, original))
{
    denied = false;
    try { await RepositoryDownloadRoutes.AttachTicketAsync(fakeHttp, get, default); }
    catch (HttpRequestException) { denied = true; }
    Check(denied && !get.Headers.Contains("X-Repository-Ticket"), "Never send a ticket to R2");
}

static bool Accept(HttpMethod method, string url, bool cookie = false, bool auth = false)
{
    using var request = new HttpRequestMessage(method, new Uri(url));
    if (cookie) request.Headers.TryAddWithoutValidation("Cookie", "session=not-forwarded");
    if (auth) request.Headers.Authorization = new("Bearer", "fixture");
    return LauncherConnectionHttp.IsPublicWebsiteRequest(request);
}
Check(LauncherSiteRoutes.All.Count == 4 &&
      LauncherSiteRoutes.All[0].Label == "https://vi.ramirinko.top/" &&
      LauncherSiteRoutes.All[1].Label == "https://vix.ramirinko.top/" &&
      LauncherSiteRoutes.All[2].Label == "https://vi.ramirinko.cc/" &&
      LauncherSiteRoutes.All[3].Label == "IP直连" &&
      LauncherSiteRoutes.All[3].SiteOrigin.AbsoluteUri == $"https://{LauncherConnectionHttp.DirectEdgeIpHost}/" &&
      LauncherSiteRoutes.All.All(route => route.ProbeUri.AbsolutePath == "/api/traffic"),
    "Four site connection routes cover vi.ramirinko.top, vix.ramirinko.top, vi.ramirinko.cc and IP-direct");

var siteRoutes = new[]
{
    new LauncherSiteRoute(LauncherSiteSource.ViTop, "vi", new Uri("https://vi.ramirinko.top"), new Uri("https://console.ramirinko.top"), new Uri("https://fixture.test/site-bad-json")),
    new LauncherSiteRoute(LauncherSiteSource.VixTop, "vix", new Uri("https://vix.ramirinko.top"), new Uri("https://vix.ramirinko.top"), new Uri("https://fixture.test/site-slow")),
    new LauncherSiteRoute(LauncherSiteSource.ViCc, "cc", new Uri("https://vi.ramirinko.cc"), new Uri("https://vi.ramirinko.cc"), new Uri("https://fixture.test/site-bad-json")),
    new LauncherSiteRoute(LauncherSiteSource.IpDirect, "ip", new Uri($"https://{LauncherConnectionHttp.DirectEdgeIpHost}"), new Uri($"https://{LauncherConnectionHttp.DirectEdgeIpHost}"), new Uri("https://fixture.test/site-ok")),
};
var siteSamples = await LauncherSiteRoutes.ProbeAsync(fakeHttp, siteRoutes, TimeSpan.FromMilliseconds(140), CancellationToken.None);
Check(siteSamples[LauncherSiteSource.ViTop].State == LauncherProbeState.Unavailable &&
      siteSamples[LauncherSiteSource.VixTop].State == LauncherProbeState.TimedOut &&
      siteSamples[LauncherSiteSource.ViCc].State == LauncherProbeState.Unavailable &&
      siteSamples[LauncherSiteSource.IpDirect].State == LauncherProbeState.Reachable,
    "Site connection probe validates traffic JSON and bounds timeouts");
Check(LauncherSiteRoutes.Select(defaults with { AutomaticSiteSource = true }, siteSamples) == LauncherSiteSource.ViTop,
    "Invalid hostname responses do not qualify for automatic IP-direct");
var hostnameTimeouts = new Dictionary<LauncherSiteSource, LauncherProbeResult>
{
    [LauncherSiteSource.ViTop] = new(LauncherProbeState.TimedOut),
    [LauncherSiteSource.VixTop] = new(LauncherProbeState.TimedOut),
    [LauncherSiteSource.ViCc] = new(LauncherProbeState.TimedOut),
    [LauncherSiteSource.IpDirect] = new(LauncherProbeState.Reachable, 1),
};
Check(LauncherSiteRoutes.Select(defaults with { AutomaticSiteSource = true }, hostnameTimeouts) == LauncherSiteSource.IpDirect,
    "Automatic routing allows restricted IP-direct after all three hostname routes time out");
var hostnameUnavailable = new Dictionary<LauncherSiteSource, LauncherProbeResult>(hostnameTimeouts)
{
    [LauncherSiteSource.ViCc] = new(LauncherProbeState.Unavailable),
};
Check(LauncherSiteRoutes.Select(defaults with { AutomaticSiteSource = true }, hostnameUnavailable) == LauncherSiteSource.ViTop,
    "An unavailable hostname route prevents automatic IP-direct fallback");
var hostnameReachable = new Dictionary<LauncherSiteSource, LauncherProbeResult>(hostnameTimeouts)
{
    [LauncherSiteSource.ViCc] = new(LauncherProbeState.Reachable, 20),
};
Check(LauncherSiteRoutes.Select(defaults with { AutomaticSiteSource = true }, hostnameReachable) == LauncherSiteSource.ViCc,
    "A reachable hostname route remains preferred over faster restricted IP-direct");
var allTimeouts = new Dictionary<LauncherSiteSource, LauncherProbeResult>
{
    [LauncherSiteSource.ViTop] = new(LauncherProbeState.TimedOut),
    [LauncherSiteSource.VixTop] = new(LauncherProbeState.TimedOut),
    [LauncherSiteSource.ViCc] = new(LauncherProbeState.TimedOut),
    [LauncherSiteSource.IpDirect] = new(LauncherProbeState.TimedOut),
};
Check(LauncherSiteRoutes.Resolve(defaults with { AutomaticSiteSource = true }, allTimeouts) is
      { EffectiveSource: LauncherSiteSource.ViTop, Automatic: true, Measured: false },
    "Automatic routing falls back to the saved hostname route when all four sources time out");
Check(LauncherSiteRoutes.Select(defaults with { AutomaticSiteSource = false, ManualSiteSource = LauncherSiteSource.VixTop }, siteSamples) == LauncherSiteSource.VixTop,
    "Manual site connection source remains selected when automatic mode is disabled");
Check(LauncherSiteRoutes.Select(defaults with { AutomaticSiteSource = false, ManualSiteSource = LauncherSiteSource.IpDirect }, siteSamples) == LauncherSiteSource.IpDirect,
    "Manual restricted IP-direct remains selectable regardless of automatic fallback policy");

async Task<IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult>> SiteRound(params string[] paths) =>
    await LauncherSiteRoutes.ProbeAsync(fakeHttp, paths.Select((path, i) =>
        siteRoutes[i] with { ProbeUri = new Uri("https://fixture.test/" + path) }).ToArray(),
        TimeSpan.FromMilliseconds(150), CancellationToken.None);

var mixed = await SiteRound("site-dns", "site-refused", "site-slow", "site-ok");
Check(mixed[LauncherSiteSource.ViTop].State == LauncherProbeState.Unreachable &&
      mixed[LauncherSiteSource.VixTop].State == LauncherProbeState.Unreachable &&
      mixed[LauncherSiteSource.ViCc].State == LauncherProbeState.TimedOut &&
      LauncherSiteRoutes.Select(defaults, mixed) == LauncherSiteSource.IpDirect &&
      !LauncherSiteRoutes.AllRoutesUnreachable(mixed),
    "DNS, refused connection and timeout qualify together when IP validates");
var resets = await SiteRound("site-tls-reset", "site-tls-io-reset", "site-tls-reset", "site-ok");
Check(resets[LauncherSiteSource.ViTop].State == LauncherProbeState.Unreachable &&
      resets[LauncherSiteSource.VixTop].State == LauncherProbeState.Unreachable &&
      LauncherSiteRoutes.Select(defaults, resets) == LauncherSiteSource.IpDirect &&
      !LauncherSiteRoutes.AllRoutesUnreachable(resets),
    "Direct and IO-wrapped TLS handshake resets qualify for restricted IP when its probe validates");
var afterHeaders = await SiteRound("site-body-reset", "site-tls-reset", "site-tls-io-reset", "site-ok");
Check(afterHeaders[LauncherSiteSource.ViTop] is { State: LauncherProbeState.Unavailable, ReceivedResponse: true } &&
      LauncherSiteRoutes.Select(defaults, afterHeaders) != LauncherSiteSource.IpDirect,
    "A reset while reading a response body cannot qualify for automatic IP");
var offline = await SiteRound("site-dns", "site-refused", "site-slow", "site-socket-timeout");
Check(LauncherSiteRoutes.AllRoutesUnreachable(offline) && LauncherSiteRoutes.AllRoutesUnreachable(allTimeouts) &&
      LauncherSiteRoutes.Select(defaults, offline) != LauncherSiteSource.IpDirect,
    "All four routes must have transport failures to confirm loss of connectivity");
var incomplete = new Dictionary<LauncherSiteSource, LauncherProbeResult>(mixed);
incomplete.Remove(LauncherSiteSource.ViCc);
Check(LauncherSiteRoutes.Select(defaults with { ManualSiteSource = LauncherSiteSource.IpDirect }, incomplete) != LauncherSiteSource.IpDirect &&
      !LauncherSiteRoutes.AllRoutesUnreachable(incomplete) &&
      !LauncherSiteRoutes.AllRoutesUnreachable(offline.Where(p => p.Key != LauncherSiteSource.IpDirect).ToDictionary()),
    "A missing hostname or IP result cannot imply IP availability or offline status");
foreach (var invalid in new[] { "site-http-error", "site-bad-json", "site-tls", "site-tls-auth", "site-tls-cancel",
    "site-tls-other", "site-tls-status", "site-cancel", "site-unknown" })
{
    var failed = await SiteRound(invalid, "site-dns", "site-refused", "site-ok");
    Check(failed[LauncherSiteSource.ViTop].State == LauncherProbeState.Unavailable &&
          LauncherSiteRoutes.Select(defaults, failed) != LauncherSiteSource.IpDirect &&
          !LauncherSiteRoutes.AllRoutesUnreachable(new Dictionary<LauncherSiteSource, LauncherProbeResult>(offline)
              { [LauncherSiteSource.ViTop] = failed[LauncherSiteSource.ViTop] }),
        $"Inconclusive result does not trigger automatic IP or offline: {invalid}");
}
bool siteCanceled = false;
try { await LauncherSiteRoutes.ProbeAsync(fakeHttp, siteRoutes, TimeSpan.FromSeconds(1), canceled.Token); }
catch (OperationCanceledException) { siteCanceled = true; }
Check(siteCanceled, "User cancellation never publishes an all-timeout site round");
var statusClock = new ProbeClock();
var retryClock = new ProbeClock();
var retry = new OnlineStatusTracker(retryClock);
retryClock.Advance(90);
Check(!retry.TryBeginReconnect(), "Normal mode does not run the recovery timer");
retry.Observe(null, true);
retryClock.Advance(59);
Check(!retry.TryBeginReconnect(), "IP limited mode waits 60 seconds after entry");
retryClock.Advance(1);
Check(retry.TryBeginReconnect() && !retry.TryBeginReconnect(), "A limited retry runs once per interval");
retryClock.Advance(55);
retry.Observe(offline);
retry.Observe(allTimeouts);
retryClock.Advance(59);
Check(!retry.TryBeginReconnect(), "Confirmed offline starts its own 60-second interval");
retryClock.Advance(1);
Check(retry.TryBeginReconnect(), "Automatic offline reconnects without a flyout");
retryClock.Advance(58);
Check(retry.TryBeginReconnect(immediate: true), "Manual recheck bypasses the wait");
retryClock.Advance(2);
Check(!retry.TryBeginReconnect(), "Manual recheck postpones the next automatic attempt");
retry.SetManualOffline(true);
retryClock.Advance(180);
Check(!retry.TryBeginReconnect(), "Stay offline suspends retries indefinitely");
retry.SetManualOffline(false);
Check(!retry.TryBeginReconnect(), "Resume does not replay missed timer ticks");
retryClock.Advance(60);
Check(retry.TryBeginReconnect(), "Auto retry resumes when the immediate probe did not recover");
retry.Observe(hostnameReachable, false);
retryClock.Advance(120);
Check(!retry.TryBeginReconnect(), "Domain recovery stops automatic retries");
retry.Report(OnlineFeature.Account, true);
retry.Report(OnlineFeature.Account, true);
retryClock.Advance(30);
retry.Tick();
retryClock.Advance(40);
retry.Report(OnlineFeature.Presence, true);
retryClock.Advance(20);
Check(retry.TryBeginReconnect(), "Feature-only limited mode retries independently of other faults");
await NetworkIsolationChecks.RunAsync(Check);
var status = new OnlineStatusTracker(statusClock);
int changes = 0;
status.Changed += () => changes++;
Check(status.Current.Mode == OnlineMode.Normal && !status.Current.ManualOffline &&
      !status.Current.DirectIp && status.Current.Failures.Count == 0,
    "Unmeasured startup begins normally");
status.Report(OnlineFeature.Danmaku, true);
status.Report(OnlineFeature.Danmaku, true);
status.Report(OnlineFeature.Account, true);
statusClock.Advance(29);
status.Tick();
Check(status.Current.Mode == OnlineMode.Normal && changes == 0, "Two early failures wait the full 30 seconds");
statusClock.Advance(1);
status.Tick();
status.Tick();
Check(status.Current.Mode == OnlineMode.Limited && changes == 1 &&
      status.Current.Failures.SequenceEqual([OnlineFeature.Danmaku]),
    "Tick reveals only repeated failures at 30 seconds and does not repeat notifications");
status.Report(OnlineFeature.Account, true);
Check(status.Current.Failures.SequenceEqual([OnlineFeature.Account, OnlineFeature.Danmaku]),
    "A second independent failure after the threshold becomes visible immediately");
status.Observe(null, true);
status.Report(OnlineFeature.Account, false);
status.Observe(null, false);
Check(status.Current.Mode == OnlineMode.Limited && !status.Current.DirectIp &&
      status.Current.Failures.SequenceEqual([OnlineFeature.Danmaku]),
    "IP recovery and account success leave an unrelated danmaku fault intact");
status.Observe(offline);
status.Observe(offline);
Check(status.Current.Mode == OnlineMode.Limited, "Reading the same failed round twice cannot enter offline mode");
status.Observe(hostnameReachable);
status.Observe(offline);
status.Observe(allTimeouts);
Check(status.Current.Mode == OnlineMode.Limited, "A working route resets the streak and old round references cannot be replayed");
status.Observe(new Dictionary<LauncherSiteSource, LauncherProbeResult>(offline));
status.Report(OnlineFeature.Downloads, false);
Check(status.Current.Mode == OnlineMode.Offline && !status.Current.ManualOffline &&
      !status.NetworkToken.IsCancellationRequested && status.Current.Failures.SequenceEqual([OnlineFeature.Danmaku]),
    "Two distinct failures outrank feature warnings without stopping independent downloads");
status.Observe(await SiteRound("site-tls", "site-refused", "site-dns", "site-unknown"));
Check(status.Current.Mode == OnlineMode.Offline, "Certificate and unknown errors alone cannot prove recovery");
status.Observe(await SiteRound("site-http-error", "site-refused", "site-dns", "site-unknown"));
Check(status.Current.Mode == OnlineMode.Limited && status.Current.Failures.SequenceEqual([OnlineFeature.Danmaku]),
    "An HTTP response ends automatic offline status but does not clear unrelated feature faults");
status.Report(OnlineFeature.Danmaku, false);
Check(status.Current.Mode == OnlineMode.Normal, "Clearing the final feature removes limited mode");
status.Observe(new Dictionary<LauncherSiteSource, LauncherProbeResult>(offline));
status.Observe(new Dictionary<LauncherSiteSource, LauncherProbeResult>(allTimeouts));
status.Observe(mixed, true);
Check(status.Current.Mode == OnlineMode.Limited && status.Current.DirectIp,
    "IP-only recovery goes directly from automatic offline to limited mode");
status.Observe(null, false);
var oldNetwork = status.NetworkToken;
status.Report(OnlineFeature.Ai, true, oldNetwork);
status.Report(OnlineFeature.Ai, true, oldNetwork);
statusClock.Advance(30);
status.Tick();
int beforeManual = changes;
status.SetManualOffline(true);
status.SetManualOffline(true);
status.Observe(new Dictionary<LauncherSiteSource, LauncherProbeResult>(hostnameReachable));
Check(oldNetwork.IsCancellationRequested && status.NetworkToken.IsCancellationRequested &&
      status.Current is { ManualOffline: true, Mode: OnlineMode.Offline } && changes == beforeManual + 1,
    "Manual offline cancels current work and cannot be reversed by a probe or duplicate command");
status.SetManualOffline(false);
status.Report(OnlineFeature.Ai, true, oldNetwork);
status.Report(OnlineFeature.Ai, true, oldNetwork);
statusClock.Advance(31);
status.Tick();
Check(status.Current.Mode == OnlineMode.Normal && !status.NetworkToken.IsCancellationRequested &&
      status.NetworkToken != oldNetwork && changes == beforeManual + 2,
    "Resume creates a fresh network lifetime and discards old failures and late reports");
status.Report(OnlineFeature.Presence, true, status.NetworkToken);
status.Report(OnlineFeature.Presence, true, status.NetworkToken);
status.Report(OnlineFeature.Presence, false, oldNetwork);
statusClock.Advance(30);
status.Tick();
Check(status.Current.Failures.SequenceEqual([OnlineFeature.Presence]),
    "A stale success cannot clear a newer lifetime's fault");
Check(!LauncherConnectionHttp.ValidatePinnedEdgeCertificate(new object(), null, null, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) &&
      LauncherConnectionHttp.ValidatePinnedEdgeCertificate(new object(), null, null, System.Net.Security.SslPolicyErrors.None),
    "Pinned edge TLS validator preserves WebPKI checks for all non-pinned targets");

Check(Accept(HttpMethod.Get, "https://vi.ramirinko.top/api/content?lang=zh-CN") &&
      Accept(HttpMethod.Get, "https://vix.ramirinko.top/api/content?lang=zh-CN") &&
      Accept(HttpMethod.Get, "https://vi.ramirinko.cc/api/content?lang=zh-CN") &&
      Accept(HttpMethod.Get, $"https://{LauncherConnectionHttp.DirectEdgeIpHost}/api/content?lang=zh-CN") &&
      Accept(HttpMethod.Get, "https://launcher.vi.ramirinko.top/api/launcher/config") &&
      Accept(HttpMethod.Post, "https://vi.ramirinko.top/api/traffic") &&
      Accept(HttpMethod.Post, "https://vix.ramirinko.top/api/traffic") &&
      Accept(HttpMethod.Post, "https://vi.ramirinko.cc/api/traffic") &&
      Accept(HttpMethod.Post, $"https://{LauncherConnectionHttp.DirectEdgeIpHost}/api/traffic") &&
      Accept(HttpMethod.Get, "https://vix.ramirinko.top/api/traffic?scope=combined") &&
      Accept(HttpMethod.Get, "https://vi.ramirinko.cc/api/traffic?scope=combined") &&
      Accept(HttpMethod.Get, $"https://{LauncherConnectionHttp.DirectEdgeIpHost}/api/traffic?scope=combined"), "Permit only anonymous allowlisted website content/config/count requests");
Check(!Accept(HttpMethod.Get, "https://evil.example/api/content") &&
      !Accept(HttpMethod.Get, "https://console.ramirinko.top/api/launcher/auth/token") &&
      !Accept(HttpMethod.Get, "https://console.vi.ramirinko.top/api/launcher/auth/token") &&
      !Accept(HttpMethod.Get, "https://vi.ramirinko.top/admin/#/profile") &&
      !Accept(HttpMethod.Post, "https://vi.ramirinko.top/api/account/save") &&
      !Accept(HttpMethod.Post, "https://vi.ramirinko.top/api/traffic?scope=combined") &&
      !Accept(HttpMethod.Get, "https://vi.ramirinko.top/api/content", cookie: true) &&
      !Accept(HttpMethod.Get, "https://vi.ramirinko.top/api/content", auth: true), "Deny auth, admin, arbitrary origins, state-changing methods, cookies and bearer credentials from the public proxy path");

string tempPath = Path.Combine(data, "connection-smoke-fixture");
Directory.CreateDirectory(tempPath);
try
{
    Directory.CreateDirectory(data);
    await ParallelDownloadChecks.RunAsync(Check, data);
    RepositorySpeedMeter.Reset();
    var dual = new Dictionary<LauncherConnectionSource, LauncherProbeResult>
    {
        [LauncherConnectionSource.R2] = new(LauncherProbeState.Reachable, 500),
        [LauncherConnectionSource.Cc] = new(LauncherProbeState.Reachable, 25)
    };
    Check(LauncherConnectionRoutes.Select(defaults, dual) == LauncherConnectionSource.R2,
        "A shorter HEAD time alone never spends CC quota");
    RepositorySpeedMeter.Record(false, 500000);
    var speedClock = new ProbeClock();
    var speed = new RepositorySpeedMeter(true, speedClock);
    bool early = false;
    for (int i = 0; i < 19; i++) { speedClock.Advance(1); early |= speed.Observe(54000); }
    speedClock.Advance(1);
    Check(!early && speed.Observe(54000) && !speed.Observe(54000), "Slow CC suggests switching exactly once after 5 + 15 seconds");
    speed.Switched();
    RepositorySpeedMeter.Reset();
    RepositorySpeedMeter.Record(false, 100000);
    RepositorySpeedMeter.Record(true, 300000);
    Check(LauncherConnectionRoutes.Select(defaults, dual) == LauncherConnectionSource.Cc,
        "Recent throughput can override HEAD latency");
    var stale = new RepositorySpeedMeter(true, speedClock);
    RepositorySpeedMeter.Reset();
    speedClock.Advance(3);
    stale.Observe(1_000_000);
    stale.Complete();
    Check(RepositorySpeedMeter.Recent(true) == 0, "A transfer from a previous network cannot overwrite fresh history");
    var cautious = new RepositorySpeedMeter(false, speedClock);
    bool unproven = false;
    for (int i = 0; i < 22; i++) { speedClock.Advance(1); unproven |= cautious.Observe(32000); }
    Check(!unproven, "An unknown alternative does not spend quota on a speed test");
    RepositorySpeedMeter.Record(true, 64000);
    speedClock.Advance(1);
    Check(cautious.Observe(32000), "Use a proven twice-as-fast CC route");
    RepositorySpeedMeter.Reset();
    string migrated = Path.Combine(data, "connection.json");
    File.WriteAllText(migrated, """{"manualSource":"GhproxyNet","proxyPort":8191,"manualSiteSource":"ViCc","automaticSource":false}""");
    Check(LauncherConnectionFile.Load() is { ManualSource: LauncherConnectionSource.R2, ProxyPort: 8191,
        ManualSiteSource: LauncherSiteSource.ViCc, AutomaticSource: false }, "A retired source cannot erase proxy or website preferences");
    File.WriteAllText(migrated, "{}");
    var migratedSettings = custom with { ProxyPort = 8123 };
    Check(LauncherConnectionFile.Save(migratedSettings) && LauncherConnectionFile.Load() == migratedSettings.Normalize(),
        "A migrated configuration remains writable and survives reload");
    string backup = migrated + ".bak";
    Check(File.ReadAllText(backup) == "{}", "Saving retains the previous live settings");
    string previous = File.ReadAllText(migrated);
    File.Move(migrated, backup, overwrite: true);
    Check(LauncherConnectionFile.Load() == migratedSettings.Normalize(), "Missing live file falls back to backup");
    var recovered = migratedSettings with { ProxyPort = 8124 };
    Check(LauncherConnectionFile.Save(recovered) && File.Exists(migrated) &&
        LauncherConnectionFile.Load() == recovered.Normalize() && File.ReadAllText(backup) == previous,
        "Saving after fallback recreates the live file without overwriting the backup");
    string current = File.ReadAllText(migrated);
    Environment.SetEnvironmentVariable("LAUNCHER_CONNECTION_DIR", tempPath);
    var stored = custom with { ProxyPort = 3128, AutomaticSource = true, ManualSource = LauncherConnectionSource.Cc };
    Check(LauncherConnectionFile.Save(stored) && LauncherConnectionFile.Load() == stored.Normalize(),
        "Round-trip persisted proxy, independent scopes and route selection");
    Check(File.ReadAllText(migrated) == current && File.ReadAllText(backup) == previous,
        "Override leaves migrated settings and their backup untouched");

    bool HasIp(IReadOnlyList<Uri> origins) => origins.Any(uri => uri.Host == LauncherConnectionHttp.DirectEdgeIpHost);
    var workshopPrimary = LauncherSiteRoutes.Get(LauncherSiteSource.ViTop).SiteOrigin;
    IReadOnlyList<Uri> CatalogOrigins() => LauncherSiteRoutes.OrderedWorkshopOrigins(workshopPrimary, anonymousCatalog: true);
    bool OnlyCatalogUsesIp() =>
        CatalogOrigins()[0] == LauncherSiteRoutes.Get(LauncherSiteSource.IpDirect).SiteOrigin &&
        CatalogOrigins().Skip(1).SequenceEqual(LauncherSiteRoutes.OrderedWorkshopOrigins(workshopPrimary)) &&
        !HasIp(LauncherSiteRoutes.OrderedWorkshopOrigins(workshopPrimary));
    var authTop = LauncherSiteRoutes.Get(LauncherSiteSource.ViTop).AuthOrigin;
    var authCc = LauncherSiteRoutes.Get(LauncherSiteSource.ViCc).AuthOrigin;
    LauncherConnectionRuntime.Apply(defaults with { AutomaticSiteSource = false, ManualSiteSource = LauncherSiteSource.ViCc });
    Check(!HasIp(CatalogOrigins()) && CatalogOrigins()[0] == LauncherSiteRoutes.Get(LauncherSiteSource.ViCc).SiteOrigin,
        "A manual hostname never implicitly appends IP to the Workshop catalog");
    Check(LauncherSiteRoutes.OrderedAuthOrigins(authTop).SequenceEqual([authCc]) &&
          LauncherSiteRoutes.OrderedAuthOrigins(authTop, authTop).SequenceEqual([authCc]),
        "Manual CC browser and session cannot fall back to a cached TOP authority before any probe");
    var devOrigin = new Uri("http://localhost:8023");
    Check(LauncherSiteRoutes.OrderedAuthOrigins(devOrigin, authCc).SequenceEqual([devOrigin]), "Local sign-in override stays isolated");
    LauncherConnectionRuntime.Apply(defaults with { AutomaticSiteSource = false, ManualSiteSource = LauncherSiteSource.IpDirect });
    Check(OnlyCatalogUsesIp() && LauncherSiteRoutes.OrderedWorkshopOrigins(devOrigin, anonymousCatalog: true).SequenceEqual([devOrigin]),
        "Manual IP only affects anonymous Workshop catalog reads and leaves local fixtures isolated");
    var repositoryRoutes = LauncherCatalogRoutes.Repositories(LauncherCatalogRoutes.RepositoryUrl);
    var themeRoutes = LauncherCatalogRoutes.Themes(new Uri(LauncherCatalogRoutes.ThemeUrl));
    Check(repositoryRoutes[0] == new Uri($"https://{LauncherConnectionHttp.DirectEdgeIpHost}/api/launcher/catalog/repos-v2") &&
          themeRoutes[0] == new Uri($"https://{LauncherConnectionHttp.DirectEdgeIpHost}/api/launcher/catalog/themes.json") &&
          repositoryRoutes.Any(r => r.AbsoluteUri == LauncherCatalogRoutes.RepositoryUrl) && themeRoutes[1].AbsoluteUri == LauncherCatalogRoutes.ThemeUrl,
        "Restricted direct IP serves anonymous catalogs first and preserves the canonical fallback");
    Check(LauncherCatalogRoutes.Repositories(LauncherCatalogRoutes.RepositoryUrl + "?test").Count == 1 &&
          LauncherCatalogRoutes.Themes(new Uri("https://custom.test/theme-packs/themes.json")).Count == 1,
        "Never mirror catalog overrides or queries");
    Check(LauncherOnlineStatus.AccountsDisabled && LauncherSiteRoutes.OrderedAuthOrigins(authTop, authTop).Count == 0 &&
          LauncherSiteRoutes.OrderedAuthOrigins(devOrigin, authCc).Count == 0,
        "Manual IP disables account routes even with a known CC gateway or development override");
    const string sameSite = """{"loginOrigin":"https://vi.ramirinko.cc","authorizationOrigin":"https://vi.ramirinko.cc"}""";
    async Task<bool> CheckCapability(string body, HttpStatusCode status = HttpStatusCode.OK, string type = "application/json")
    {
        using var http = new HttpClient(new SignInFixture(body, status, type));
        return await LauncherSiteRoutes.CheckCcSignInAsync(http, CancellationToken.None);
    }
    Check(await CheckCapability(sameSite), "CC confirms both browser endpoints without a login request");
    Check(!await CheckCapability(sameSite.Replace("loginOrigin\":\"https://vi.ramirinko.cc", "loginOrigin\":\"https://account.ramirinko.top")) &&
          !await CheckCapability(sameSite.Replace("authorizationOrigin\":\"https://vi.ramirinko.cc", "authorizationOrigin\":\"https://console.ramirinko.top")),
        "CC refuses a TOP login or consent origin");
    Check(!await CheckCapability(sameSite, HttpStatusCode.Redirect) && !await CheckCapability(sameSite, type: "text/html") &&
          !await CheckCapability("{}") && !await CheckCapability("{") && !await CheckCapability(sameSite.PadRight(8193)),
        "CC rejects redirects, old HTML, incomplete, malformed and oversized capability responses");
    Task<bool> Recheck(IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> results, bool force = false) =>
        LauncherConnectionRuntime.RecheckSiteRoutesAsync((_, _) => Task.FromResult(results), CancellationToken.None, force);
    LauncherConnectionRuntime.Apply(defaults);
    Check(LauncherSiteRoutes.OrderedAuthOrigins(authTop)[0] == authTop, "Default login keeps TOP first");
    Check(LauncherSiteRoutes.OrderedAuthOrigins(authTop, authCc).SequenceEqual([authCc]),
        "Automatic login through CC keeps its session on CC before the first measurement");
    Check(!HasIp(LauncherSiteRoutes.OrderedAuthOrigins()) && !HasIp(LauncherSiteRoutes.OrderedSiteOrigins()) && !HasIp(CatalogOrigins()),
        "Automatic business routes exclude IP before the first full measurement");
    Check(!HasIp(LauncherCatalogRoutes.Repositories(LauncherCatalogRoutes.RepositoryUrl)) &&
          !HasIp(LauncherCatalogRoutes.Themes(new Uri(LauncherCatalogRoutes.ThemeUrl))),
        "Hostname mode never appends a direct IP for anonymous catalogs");
    Check(await Recheck(resets) && OnlyCatalogUsesIp() && LauncherOnlineStatus.AccountsDisabled && LauncherSiteRoutes.OrderedAuthOrigins().Count == 0 &&
          LauncherSiteRoutes.OrderedSiteOrigins()[0].Host == LauncherConnectionHttp.DirectEdgeIpHost,
        "Automatic IP fallback disables authentication while preserving public content");
    Check(await Recheck(hostnameUnavailable) && LauncherConnectionRuntime.SiteRouteDecision.EffectiveSource == LauncherSiteSource.IpDirect,
        "A hostname HTTP error does not count as recovery while IP is still usable");
    var cached = LauncherConnectionRuntime.LastSiteProbeResults;
    LauncherConnectionRuntime.Apply(defaults with { ProxyDownloads = false });
    Check(!LauncherConnectionRuntime.PublishSiteProbeResults(LauncherConnectionRuntime.Settings, cached) &&
          ReferenceEquals(cached, LauncherConnectionRuntime.LastSiteProbeResults) &&
          LauncherConnectionRuntime.SiteRouteDecision.EffectiveSource == LauncherSiteSource.IpDirect,
        "Retained results after a download preference edit are not a new measurement");
    Check(!await LauncherConnectionRuntime.RecheckSiteRoutesAsync((_, _) => Task.FromResult(offline), canceled.Token) &&
          ReferenceEquals(cached, LauncherConnectionRuntime.LastSiteProbeResults),
        "Canceled background checks leave the active IP and last measurement in place");
    Check(await Recheck(hostnameReachable) && LauncherConnectionRuntime.SiteRouteDecision.EffectiveSource == LauncherSiteSource.ViCc &&
          !LauncherOnlineStatus.AccountsDisabled && LauncherSiteRoutes.OrderedAuthOrigins(authTop, authTop).SequenceEqual([authCc]) &&
          !HasIp(LauncherSiteRoutes.OrderedSiteOrigins()) && !HasIp(CatalogOrigins()) &&
          (string?)AppContext.GetData("LauncherVI.PreferredSiteHost") == "vi.ramirinko.cc",
        "Recovery restores the first working hostname and removes IP from automatic failover");
    await CcGrantChecks.RunAsync(Check);
    Check(!await Recheck(mixed) && await Recheck(mixed, force: true),
        "Healthy routes do not poll unless a business failure requests a fresh measurement");
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = LauncherConnectionRuntime.RecheckSiteRoutesAsync(async (_, _) =>
    {
        entered.SetResult();
        await release.Task;
        return mixed;
    }, CancellationToken.None);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(!await Recheck(mixed, force: true), "Overlapping automatic probes are coalesced");
    LauncherConnectionRuntime.PublishSiteProbeResults(LauncherConnectionRuntime.Settings, hostnameReachable);
    release.SetResult();
    Check(!await pending && LauncherConnectionRuntime.SiteRouteDecision.EffectiveSource == LauncherSiteSource.ViCc,
        "A late background probe cannot overwrite a more recent interactive probe");
    LauncherConnectionRuntime.Apply(defaults with { ManualSiteSource = LauncherSiteSource.IpDirect });
    foreach (var domain in new[] { LauncherSiteSource.ViTop, LauncherSiteSource.VixTop, LauncherSiteSource.ViCc })
    {
        var recoveredDomain = new Dictionary<LauncherSiteSource, LauncherProbeResult>(mixed)
            { [domain] = new(LauncherProbeState.Reachable, 500) };
        Check(await Recheck(mixed, force: true) && await Recheck(recoveredDomain) &&
              LauncherConnectionRuntime.SiteRouteDecision is { Automatic: true, ManualSource: LauncherSiteSource.IpDirect } route &&
              route.EffectiveSource == domain && LauncherConnectionFile.Load().ManualSiteSource == LauncherSiteSource.IpDirect &&
              LauncherSiteRoutes.OrderedAuthOrigins(authTop, authCc).SequenceEqual([authCc]),
            $"A restored hostname preserves the active CC session and saved IP preference: {domain}");
    }
    var manualIp = defaults with { AutomaticSiteSource = false, ManualSiteSource = LauncherSiteSource.IpDirect };
    LauncherConnectionRuntime.Apply(manualIp);
    Check(!await Recheck(hostnameReachable) && await Recheck(hostnameReachable, force: true) &&
          LauncherConnectionRuntime.SiteRouteDecision.EffectiveSource == LauncherSiteSource.IpDirect &&
          LauncherOnlineStatus.Current is { DirectIp: true, Mode: OnlineMode.Limited },
        "Manual IP never automatically switches to a hostname");
    LauncherConnectionRuntime.Apply(defaults);
    Check(await Recheck(offline, force: true) && await Recheck(hostnameReachable) &&
          LauncherConnectionRuntime.SiteRouteDecision.EffectiveSource == LauncherSiteSource.ViCc,
        "An offline automatic route can recover on the next presence tick");
    Check(!await LauncherConnectionRuntime.RecheckSiteRoutesAsync((_, _) =>
        {
            LauncherConnectionRuntime.Apply(custom);
            LauncherConnectionRuntime.Apply(defaults);
            return Task.FromResult(mixed);
        }, CancellationToken.None, force: true) && !LauncherConnectionRuntime.HasSiteProbeResults,
        "A proxy change and reversal during the probe still invalidates the old measurement");
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken activeProbe = default;
    var probing = LauncherConnectionRuntime.RecheckSiteRoutesAsync(async (_, token) =>
    {
        activeProbe = token;
        started.SetResult();
        await finish.Task;
        return mixed;
    }, CancellationToken.None, force: true);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    LauncherOnlineStatus.SetManualOffline(true);
    Check(activeProbe.IsCancellationRequested && !LauncherConnectionRuntime.PublishSiteProbeResults(defaults, mixed),
        "Manual offline cancels a running route probe and blocks interactive results");
    LauncherOnlineStatus.SetManualOffline(false);
    finish.SetResult();
    Check(!await probing && !LauncherConnectionRuntime.HasSiteProbeResults &&
          LauncherOnlineStatus.Current.Mode == OnlineMode.Normal,
        "Results completing after a rapid offline and online transition are discarded");
    LauncherOnlineStatus.SetManualOffline(true);
    Check(!await Recheck(mixed, force: true) && !await Recheck(offline),
        "Manual offline blocks forced and automatic route probes");
    LauncherOnlineStatus.SetManualOffline(false);
    Check(await Recheck(offline) && LauncherOnlineStatus.Current.Mode == OnlineMode.Normal &&
          await Recheck(offline) && LauncherOnlineStatus.Current.Mode == OnlineMode.Offline &&
          await Recheck(hostnameReachable) && LauncherOnlineStatus.Current.Mode == OnlineMode.Normal,
        "Runtime publishes each completed site round and resets offline on validated recovery");
    await Recheck(offline, force: true);
    await Recheck(offline, force: true);
    var endpoint = new SessionFixture();
    using var http = new HttpClient(OnlineOperation.Guard(endpoint)) { BaseAddress = new Uri("https://fixture.test/") };
    using var streamed = await http.GetAsync("ok", HttpCompletionOption.ResponseHeadersRead);
    using var body = await streamed.Content.ReadAsStreamAsync();
    Check(await body.ReadAsync(new byte[1]) == 1 && streamed.Content.Headers.ContentLength == 3,
        "Automatic offline still permits an independent download and preserves its headers");
    var inFlight = http.GetAsync("block");
    await endpoint.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
    LauncherOnlineStatus.SetManualOffline(true);
    bool stopped = false;
    try { await inFlight; } catch (HttpRequestException) { stopped = true; }
    Check(stopped && endpoint.Stopped, "Manual offline cancels in-flight requests");
    bool closed = false;
    try { await body.ReadAsync(new byte[1]); } catch (IOException) { closed = true; }
    Check(closed, "Manual offline stops a live response stream with a recoverable I/O error");
    bool blocked = false;
    try { using var rejected = await http.GetAsync("ok"); } catch (HttpRequestException) { blocked = true; }
    Check(blocked && endpoint.Requests == 2, "Manual offline rejects new requests before transport");
    LauncherOnlineStatus.SetManualOffline(false);
    Check(LauncherOnlineStatus.Current is { ManualOffline: false, Mode: OnlineMode.Offline } &&
          await Recheck(offline, force: true) && LauncherOnlineStatus.Current.Mode == OnlineMode.Offline,
        "An unsuccessful reconnect never flashes normal status");
    Check(await Recheck(hostnameReachable, force: true) && LauncherOnlineStatus.Current.Mode == OnlineMode.Normal &&
          (await http.GetByteArrayAsync("ok")).SequenceEqual(new byte[] { 1, 2, 3 }),
        "A fresh connection resumes existing clients and preserves buffered responses");
}
finally
{
    Environment.SetEnvironmentVariable("LAUNCHER_CONNECTION_DIR", null);
    string root = Path.GetFullPath(data);
    string target = Path.GetFullPath(tempPath);
    if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Refusing to clean up outside the connection smoke fixture directory.");
    Directory.Delete(target, recursive: true);
    if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
}

Console.WriteLine($"CONNECTION SMOKE: {passed} passed, 0 failed.");

sealed class SignInFixture(string body, HttpStatusCode status, string type) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri != "https://vi.ramirinko.cc/api/launcher/auth/capabilities" ||
            request.Headers.Authorization != null || request.Headers.Contains("Cookie") || request.Content != null)
            throw new InvalidOperationException("CC capabilities require an anonymous same-site GET");
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, type) });
    }
}

sealed class SessionFixture : HttpMessageHandler
{
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Stopped { get; private set; }
    internal int Requests { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests++;
        if (request.RequestUri!.AbsolutePath == "/block")
        {
            Started.SetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(4), token); }
            finally { Stopped = token.IsCancellationRequested; }
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
    }
}

sealed class ProbeClock : TimeProvider
{
    private long _seconds;
    public override long TimestampFrequency => 1;
    public override long GetTimestamp() => _seconds;
    internal void Advance(int seconds) => _seconds += seconds;
}

sealed class GuestQuotaHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri!.AbsolutePath != "/api/repository/quota" ||
            request.Headers.Authorization != null || request.Headers.Contains("X-Repository-Grant"))
            throw new InvalidOperationException("Guest must only read anonymous quota");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
            """{"limitBytes":1500000000,"usedBytes":1600000000,"remainingBytes":0,"resetAt":"2030-01-06T16:00:00Z"}""") });
    }
}

sealed class FixtureHandler(byte[] fixture) : HttpMessageHandler
{
    private static SocketException Reset() => new((int)SocketError.ConnectionReset);

    private sealed class ResetStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "body reset", Reset());
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return request.RequestUri!.AbsolutePath switch
        {
            "/direct" or "/mirror" when request.Method == HttpMethod.Head => new(HttpStatusCode.OK) { Content = new ByteArrayContent(fixture) },
            "/api/repository/files/files/a%20b.zip" when request.Method == HttpMethod.Head => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8]) },
            "/api/repository/quota" => new(HttpStatusCode.OK) { Content = new StringContent("""{"limitBytes":3000000000,"usedBytes":2999999994,"remainingBytes":6,"resetAt":"2030-01-06T16:00:00Z"}""") },
            "/api/repository/ticket" when request.Method == HttpMethod.Post &&
                (await request.Content!.ReadAsStringAsync(cancellationToken)).Contains("files/a%20b.zip") =>
                new(HttpStatusCode.OK) { Content = new StringContent("""{"ticket":"test-fixture-example-token"}""") },
            "/bad-hash" => new(HttpStatusCode.OK) { Content = new ByteArrayContent("not the fixture"u8.ToArray()) },
            "/redirect" => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://fixture.test/direct") } },
            "/slow" or "/site-slow" => await SlowAsync(cancellationToken),
            "/site-ok" => new(HttpStatusCode.OK) { Content = new StringContent("{\"online\":42,\"totalVisits\":1000,\"windowSeconds\":90}", System.Text.Encoding.UTF8, "application/json") },
            "/site-bad-json" => new(HttpStatusCode.OK) { Content = new StringContent("<html>blocked</html>", System.Text.Encoding.UTF8, "text/html") },
            "/site-dns" => throw new HttpRequestException(HttpRequestError.NameResolutionError),
            "/site-refused" => throw new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)),
            "/site-socket-timeout" => throw new HttpRequestException(HttpRequestError.ConnectionError, "timeout",
                new SocketException((int)SocketError.TimedOut)),
            "/site-tls" => throw new HttpRequestException(HttpRequestError.SecureConnectionError),
            "/site-tls-reset" => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "reset", Reset()),
            "/site-tls-io-reset" => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "reset",
                new IOException("read failed", Reset())),
            "/site-tls-auth" => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS",
                new IOException("read failed", new AuthenticationException("certificate rejected", Reset()))),
            "/site-tls-cancel" => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS",
                new OperationCanceledException("cancelled", Reset())),
            "/site-tls-other" => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS",
                new SocketException((int)SocketError.ConnectionAborted)),
            "/site-tls-status" => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "HTTP",
                Reset(), HttpStatusCode.BadGateway),
            "/site-body-reset" => new(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ResetStream()) { Headers = { ContentType = new("application/json") } }
            },
            "/site-cancel" => throw new OperationCanceledException(),
            "/site-unknown" => throw new HttpRequestException("unknown"),
            "/site-http-error" => new(HttpStatusCode.ServiceUnavailable),
            _ => new(HttpStatusCode.NotFound),
        };
    }

    private static async Task<HttpResponseMessage> SlowAsync(CancellationToken cancellation)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        return new(HttpStatusCode.OK);
    }
}
