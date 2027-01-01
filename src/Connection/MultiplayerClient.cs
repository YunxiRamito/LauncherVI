using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LauncherVI;

internal static class MultiplayerClient
{
    private const string Route = "/api/launcher/multiplayer/servers";
    private static readonly Uri Primary = new("https://vi.ramirinko.top");
    // UTF-8 JSON, never HTML. Escaping every CJK character would exceed the application body limit.
    private static readonly JsonSerializerOptions ApplicationJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static async Task<MultiplayerListing[]> DirectoryAsync(CancellationToken token)
    {
#if DEBUG
        // The isolated UI fixture must never contact a real site or account.
        if (LauncherSingleInstance.NotificationProbe)
        {
            static Dictionary<string, string> Local(string cn, string tw, string en, string ja) =>
                new() { ["zh-CN"] = cn, ["zh-Hant"] = tw, ["en"] = en, ["ja"] = ja };
            return
            [
                new("ursa", Local("Ursa 官方同屏飙车服", "Ursa 官方同屏飆車服", "Ursa Racing", "Ursa 公式レース"),
                    Local("从海岸公路出发，与车队一起夜跑。", "從海岸公路出發，與車隊一起夜跑。",
                        "Join the crew for a night run along the coast.", "仲間と海沿いの道を走るナイトレース。"),
                    Local("开放车库之夜\n欢迎参加本周的车库聚会。", "開放車庫之夜\n歡迎參加本週的車庫聚會。",
                        "Open garage night", "ガレージナイト"),
                    ["skuza-oss/vodka"], 11, [214], ["community.ursa"], "", "online", 8, 24, "login", false,
                    Cover: JsonSerializer.SerializeToElement(Environment.GetEnvironmentVariable("LAUNCHER_VI_MP_FIXTURE_COVER")),
                    CoverSha256: JsonSerializer.SerializeToElement(Environment.GetEnvironmentVariable("LAUNCHER_VI_MP_FIXTURE_SHA256")),
                    Icon: JsonSerializer.SerializeToElement("/preview/garage.webp"),
                    Notices: JsonSerializer.SerializeToElement(new[]
                    {
                        new { text = Local("开放车库之夜\n查看[服规](https://example.org/rules)和[路线](https://example.org/map)。",
                            "開放車庫之夜\n查看[服規](https://example.org/rules)和[路線](https://example.org/map)。",
                            "Open garage night\nSee the [rules](https://example.org/rules) and [route](https://example.org/map).",
                            "ガレージナイト\n[ルール](https://example.org/rules)と[コース](https://example.org/map)を確認してください。"),
                            image = "/preview/garage.webp" },
                        new { text = Local("周末活动照常举行。", "週末活動照常舉行。", "Weekend events are on.", "週末のイベントは予定どおりです。"),
                            image = "/preview/unavailable.webp" }
                    })),
                new("harbor", Local("Harbor 漂移俱乐部", "Harbor 漂移俱樂部", "Harbor Drift Club", "Harbor ドリフトクラブ"),
                    Local("在港区练习漂移，挑战单圈纪录。", "在港區練習漂移，挑戰單圈紀錄。",
                        "Practice drifts and chase lap records at the docks.", "港でドリフトを練習してラップ記録に挑戦。"),
                    new(), ["skuza-oss/vodka"], 11, [214], [], "", "maintenance", null, null, "whitelist", true,
                    Cover: JsonSerializer.SerializeToElement("/preview/harbor-cover.png"),
                    Icon: JsonSerializer.SerializeToElement("/preview/harbor.png"),
                    PresentationData: JsonSerializer.SerializeToElement(new { mode = "icon", title = "HARBOR" })),
                new("sunset", Local("Sunset 自由漫游", "Sunset 自由漫遊", "Sunset Free Roam", "Sunset フリー走行"),
                    Local("结伴探索城市，随时停下拍照。", "結伴探索城市，隨時停下拍照。",
                        "Explore the city together and stop for photos.", "街を巡りながらお気に入りの一枚を撮影。"),
                    new(), ["skuza-oss/vodka"], 11, [214], [], "", "offline", null, null, "login", false,
                    Icon: JsonSerializer.SerializeToElement("/preview/sunset.png")),
                new("coast", Local("Coast 海岸", "Coast 海岸", "Coast", "Coast 海岸"), new(), new(),
                    ["skuza-oss/vodka"], 11, [214], [], "", "online", 2, 24, "third_party", false)
            ];
        }
#endif
        return MultiplayerListing.Read(await RequestAsync("", false, null, token));
    }

    internal static async Task<MultiplayerServer> ConnectAsync(MultiplayerServer server, int build, CancellationToken token,
        MultiplayerLogin? login = null)
    {
        if (server.Listing is not { } listing) return server;
        if (!listing.SupportsAccess || !listing.Joinable || !listing.Supported || !listing.Accepts(build))
            throw new InvalidDataException();
        byte[] data = await RequestAsync($"/{listing.Id}/connect", true, null, token, login);
        try { return listing.Resolve(server, data, build); }
        finally { Array.Clear(data); }
    }

    internal static async Task<MultiplayerApplication> ApplicationAsync(MultiplayerListing listing, string[]? answers,
        MultiplayerLogin login, CancellationToken token)
    {
        if (listing.Access != "whitelist" || answers is not null && (!listing.AcceptApplications ||
            answers.Length != (listing.Questions?.Length ?? 0) || answers.Any(answer =>
                string.IsNullOrWhiteSpace(answer) || answer.Length > 1000))) throw new InvalidDataException();
        string route = $"/{listing.Id}/" + (answers is null ? "access" : "apply");
        var body = answers is null ? null : JsonSerializer.SerializeToUtf8Bytes(new { answers, acceptRules = true }, ApplicationJson);
        var data = await RequestAsync(route, true, body, token, login);
        var result = JsonSerializer.Deserialize<MultiplayerApplication>(data, MultiplayerListing.Json);
        if (result?.ServerId != listing.Id || result.Status is not
            ("none" or "pending" or "supplement" or "approved" or "rejected" or "revoked" or "banned" or "expired"))
            throw new InvalidDataException();
        return result;
    }

    private static async Task<byte[]> RequestAsync(string path, bool authenticated, byte[]? body, CancellationToken token,
        MultiplayerLogin? login = null)
    {
        token.ThrowIfCancellationRequested();
        if (authenticated && login?.Current != true)
            throw new HttpRequestException("Authentication required", null, HttpStatusCode.Unauthorized);
        // Only the public directory and server details/notices can contain the full multilingual copy.
        int limit = authenticated ? 64 * 1024 : path.Length == 0 ? 4 * 1024 * 1024 : 384 * 1024;
        IReadOnlyList<Uri> sites = authenticated ? [Primary] : LauncherSiteRoutes.OrderedWorkshopOrigins(Primary);
        foreach (var site in sites)
        {
            if (site.Scheme != Uri.UriSchemeHttps || !site.IsDefaultPort || site.UserInfo.Length != 0 ||
                site.Host is not ("vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc"))
                continue;
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(site, Route + path));
            if (authenticated)
            {
                if (site != Primary || login!.Bearer() is not { Length: > 0 } bearer) throw new OperationCanceledException();
                request.Headers.Authorization = new("Bearer", bearer);
            }
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new("application/json");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(authenticated ? 12 : 4));
            try
            {
                byte[] bytes = await LauncherData.RequestAsync(request, limit, timeout.Token);
                if (token.IsCancellationRequested || authenticated && !login!.Current)
                {
                    Array.Clear(bytes);
                    throw new OperationCanceledException(token);
                }
                return bytes;
            }
            catch (Exception) when (authenticated && !login!.Current) { throw new OperationCanceledException(token); }
            // Never replay authenticated requests, application submissions or authoritative denials.
            catch (HttpRequestException ex) when (!authenticated && (ex.StatusCode is null or >= HttpStatusCode.InternalServerError)) { }
            catch (OperationCanceledException) when (!authenticated && !token.IsCancellationRequested) { }
        }
        throw new HttpRequestException("Multiplayer directory unavailable");
    }
}
