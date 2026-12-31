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

    internal static async Task<byte[]> PreviewAsync(Uri uri, bool video, CancellationToken token)
    {
        if (!MultiplayerMedia.Trusted(uri)) throw new InvalidDataException();
        // The public, cookie-free client disallows redirects. Never ask for a
        // connection ticket, send account data, or hand a URL to a decoder.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(video ? 15 : 6));
        byte[] bytes = await LauncherData.RequestAsync(request, (video ? 48 : 6) * 1024 * 1024, timeout.Token);
        token.ThrowIfCancellationRequested();
        if (!ContainsPreview(bytes, video)) throw new InvalidDataException();
        return bytes;
    }

    private static bool ContainsPreview(ReadOnlySpan<byte> bytes, bool video)
    {
        if (bytes.Length < 12) return false;
        if (video) return bytes[4..8].SequenceEqual("ftyp"u8);
        return bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            bytes.StartsWith(new byte[] { 255, 216, 255 }) ||
            (bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8));
    }

    internal static async Task<MultiplayerServer> ConnectAsync(MultiplayerServer server, int build, CancellationToken token)
    {
        if (server.Listing is not { } listing) return server;
        if (!listing.Joinable || !listing.Supported) throw new InvalidDataException();
        byte[] data = await RequestAsync($"/{listing.Id}/connect", listing.Access != "public", null, token);
        return listing.Resolve(server, data, build);
    }

    internal static async Task<MultiplayerApplication> ApplicationAsync(MultiplayerListing listing, string[]? answers,
        string accountToken, CancellationToken token)
    {
        string route = $"/{listing.Id}/" + (answers is null ? "access" : "apply");
        var body = answers is null ? null : JsonSerializer.SerializeToUtf8Bytes(new { answers, acceptRules = true }, ApplicationJson);
        var data = await RequestAsync(route, true, body, token, accountToken);
        var result = JsonSerializer.Deserialize<MultiplayerApplication>(data, MultiplayerListing.Json);
        if (result?.ServerId != listing.Id || result.Status is not
            ("none" or "pending" or "supplement" or "approved" or "rejected" or "revoked" or "banned" or "expired"))
            throw new InvalidDataException();
        return result;
    }

    internal static string AccountToken() => LauncherAccountClient.CurrentAccessToken is { Length: > 0 } bearer &&
        !(LauncherAccountClient.TokenRemaining <= TimeSpan.Zero) ? bearer :
        throw new HttpRequestException("Authentication required", null, HttpStatusCode.Unauthorized);

    private static async Task<byte[]> RequestAsync(string path, bool authenticated, byte[]? body, CancellationToken token,
        string? accountToken = null)
    {
        string? bearer = authenticated ? accountToken ?? AccountToken() : null;
        IReadOnlyList<Uri> sites = authenticated ? [Primary] : LauncherSiteRoutes.OrderedWorkshopOrigins(Primary);
        foreach (var site in sites)
        {
            if (site.Scheme != Uri.UriSchemeHttps || site.Host is not ("vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc"))
                continue;
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(site, Route + path));
            if (bearer is not null)
            {
                if (site != Primary || bearer != AccountToken()) throw new OperationCanceledException();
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
                if (bearer is not null && bearer != AccountToken()) throw new OperationCanceledException();
                return bytes;
            }
            // Never replay authenticated requests, application submissions or authoritative denials.
            catch (HttpRequestException ex) when (!authenticated && (ex.StatusCode is null or >= HttpStatusCode.InternalServerError)) { }
            catch (OperationCanceledException) when (!authenticated && !token.IsCancellationRequested) { }
        }
        throw new HttpRequestException("Multiplayer directory unavailable");
    }
}
