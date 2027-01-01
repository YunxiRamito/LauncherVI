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
            return [new MultiplayerListing("ursa", new() { ["zh-CN"] = "Ursa" }, new(), new(),
                ["skuza-oss/vodka"], 11, [214], ["community.ursa"], "", "unknown", null, null, "public", false)];
#endif
        return MultiplayerListing.Read(await RequestAsync("", false, null, token));
    }

    internal static async Task<MultiplayerServer> ConnectAsync(MultiplayerServer server, int build, CancellationToken token,
        MultiplayerLogin? login = null)
    {
        if (server.Listing is not { } listing) return server;
        if (!listing.Joinable || !listing.Supported || !listing.Accepts(build)) throw new InvalidDataException();
        byte[] data = await RequestAsync($"/{listing.Id}/connect", listing.Access != "public", null, token, login);
        return listing.Resolve(server, data, build);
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
                byte[] bytes = await LauncherData.RequestAsync(request, path.Length == 0 ? 4 * 1024 * 1024 : 65536, timeout.Token);
                token.ThrowIfCancellationRequested();
                if (authenticated && !login!.Current) throw new OperationCanceledException();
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
