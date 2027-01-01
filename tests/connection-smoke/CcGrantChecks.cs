using System.Net;
using System.Net.Http.Json;

namespace LauncherVI;

// Only the account state and transport are fixtures. The quota, proof cache and
// ticket flows run the same partial classes as the launcher.
internal static class LauncherAccountClient
{
    internal static string? CurrentAccessToken { get; set; }
    internal static TimeSpan? TokenRemaining { get; set; } = TimeSpan.FromHours(1);
}

internal static class LauncherData
{
    internal static HttpClient Http { get; set; } = null!;
    internal static Uri ServiceOrigin(string variable, string production) => new(production);
    internal static Task<byte[]> RequestAsync(HttpRequestMessage request, int maxBytes, CancellationToken cancellation) =>
        throw new InvalidOperationException("Dashboard parsing must remain offline in this fixture.");
}

internal static class CcGrantChecks
{
    private static readonly string Challenge = new('A', 64);
    private static readonly string Grant = Challenge + new string('B', 86);

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var gateway = new Gateway();
        using var auth = new HttpClient(gateway);
        LauncherData.Http = auth;
        var service = new Mirror();
        using var mirror = new HttpClient(service);
        var domain = LauncherConnectionRuntime.Settings;
        var ip = domain with { AutomaticSiteSource = false, ManualSiteSource = LauncherSiteSource.IpDirect };
        void UseIp() => LauncherConnectionRuntime.Apply(ip);
        void Restore() => LauncherConnectionRuntime.Apply(domain);
        try
        {
            async Task<long> Limit() => (await RepositoryDownloadRoutes.ReadQuotaAsync(mirror, default)).LimitBytes;
            LauncherAccountClient.CurrentAccessToken = "fixture-one";
            check(await Limit() == 3_000_000_000 && gateway.Calls == 1,
                "CC-only login upgrades the IP quota through the CC HTTPS gateway without TOP");
            using var file = new HttpRequestMessage(HttpMethod.Get, RepositoryDownloadRoutes.CcRoot + "repo/package.zip");
            await RepositoryDownloadRoutes.AttachTicketAsync(mirror, file, default);
            check(file.Headers.Contains("X-Repository-Ticket") && file.Headers.Authorization == null &&
                !file.Headers.Contains("X-Repository-Grant") && await Limit() == 3_000_000_000 && gateway.Calls == 1,
                "Quota and ticket reuse the proof while the file receives only its ticket");
            LauncherAccountClient.CurrentAccessToken = null;
            check(await Limit() == 1_500_000_000 && gateway.Calls == 1, "Logout immediately disables cached proof");
            LauncherAccountClient.CurrentAccessToken = "fixture-two";
            gateway.Status = HttpStatusCode.TemporaryRedirect;
            check(await Limit() == 1_500_000_000 && gateway.Calls == 2,
                "A new session cannot reuse the old proof or accept a redirected grant");
            gateway.Status = HttpStatusCode.Unauthorized;
            check(await Limit() == 1_500_000_000 && gateway.Calls == 3,
                "Rejected CC proof leaves guest quota without retrying other authorities");
            gateway.Status = HttpStatusCode.OK;
            gateway.OnRequest = () => LauncherAccountClient.CurrentAccessToken = "fixture-three";
            check(await Limit() == 1_500_000_000 && gateway.Calls == 4,
                "Account switching during a grant exchange discards the old response");
            LauncherAccountClient.TokenRemaining = TimeSpan.Zero;
            check(await Limit() == 1_500_000_000 && gateway.Calls == 4,
                "Expired credentials are not sent to the CC gateway");
            LauncherAccountClient.TokenRemaining = TimeSpan.FromHours(1);
            gateway.OnRequest = null;
            check(await Limit() == 3_000_000_000 && gateway.Calls == 5, "Fresh account can obtain a new signed quota");
            UseIp();
            check(await Limit() == 1_500_000_000 && gateway.Calls == 5 && !service.LastProven,
                "IP mode ignores existing proof and never requests a new grant");
            async Task<string> Ticket()
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, RepositoryDownloadRoutes.CcRoot + "repo/package.zip");
                await RepositoryDownloadRoutes.AttachTicketAsync(mirror, request, default);
                return request.Headers.GetValues("X-Repository-Ticket").Single();
            }
            check(await Ticket() == Mirror.GuestTicket && gateway.Calls == 5,
                "Guest ticket remains available while account access is disabled");
            Restore();
            check(await Limit() == 3_000_000_000 && gateway.Calls == 6,
                "Returning to a domain restores account quota using a fresh proof");
            service.OnProven = UseIp;
            check(await Limit() == 1_500_000_000 && !service.LastProven,
                "A quota response arriving after an IP switch is replaced by a guest query");
            Restore();
            gateway.OnRequest = () => { UseIp(); Restore(); };
            check(await Limit() == 1_500_000_000 && gateway.Calls == 7,
                "A rapid switch to IP and back invalidates an in-flight grant");
            gateway.OnRequest = null;
            service.OnProven = null;
            check(await Limit() == 3_000_000_000 && gateway.Calls == 8,
                "Late grants cannot enter the cache across IP transitions");
            service.OnProven = UseIp;
            check(await Ticket() == Mirror.GuestTicket && !service.LastProven,
                "A late authenticated download ticket is discarded and replaced by a guest ticket");
        }
        finally
        {
            Restore();
            LauncherAccountClient.CurrentAccessToken = null;
            LauncherAccountClient.TokenRemaining = TimeSpan.FromHours(1);
            LauncherData.Http = null!;
        }
    }

    private sealed class Gateway : HttpMessageHandler
    {
        internal int Calls;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal Action? OnRequest;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            if (request.Method != HttpMethod.Post || request.Content != null ||
                request.RequestUri?.AbsoluteUri != "https://vi.ramirinko.cc/api/launcher/repository/grant" ||
                request.Headers.Authorization?.Scheme != "Bearer" ||
                request.Headers.Authorization.Parameter != LauncherAccountClient.CurrentAccessToken ||
                request.Headers.GetValues("X-Repository-Challenge").Single() != Challenge ||
                request.Headers.CacheControl?.NoStore != true)
                throw new InvalidOperationException("Unexpected credential destination or grant request");
            Calls++;
            OnRequest?.Invoke();
            var response = new HttpResponseMessage(Status) { Content = JsonContent.Create(new { grant = Grant }) };
            if (Status == HttpStatusCode.TemporaryRedirect) response.Headers.Location = new Uri("https://console.ramirinko.top/");
            return Task.FromResult(response);
        }
    }

    private sealed class Mirror : HttpMessageHandler
    {
        internal const string GuestTicket = "single-use-guest-download-ticket";
        internal bool LastProven;
        internal Action? OnProven;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            if (request.RequestUri is not { Scheme: "https", Host: RepositoryDownloadRoutes.EdgeHost, IsDefaultPort: true } uri ||
                request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
                throw new InvalidOperationException("Unexpected download authority or leaked account token");
            bool proven = request.Headers.TryGetValues("X-Repository-Grant", out var values) && values.Single() == Grant;
            LastProven = proven;
            if (proven) OnProven?.Invoke();
            if (uri.AbsolutePath == "/api/repository/ticket" && request.Method == HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new { ticket = proven ? "single-use-download-ticket" : GuestTicket }) });
            if (uri.AbsolutePath != "/api/repository/quota" || request.Method != HttpMethod.Get)
                throw new InvalidOperationException("Unexpected request to download mirror");
            long limit = proven ? 3_000_000_000L : 1_500_000_000L;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                limitBytes = limit, usedBytes = 0, remainingBytes = limit, resetAt = "2030-01-06T16:00:00Z", challenge = Challenge
            }) });
        }
    }
}
