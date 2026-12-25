using System.Net;
using System.Text.Json;

namespace LauncherVI;

internal static class LauncherAccountClient
{
    internal const string DefaultAuthOrigin = "https://example.invalid";
    internal static string? CurrentAccessToken { get; set; }
}

// Route the real client to an in-memory feed. No account, cookies or network access.
internal static class LauncherData
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static Uri ServiceOrigin(string variable, string production) => new(production);
    internal static readonly List<(Uri? Uri, bool Auth)> Calls = [];
    internal static string? Response { get; set; }

    internal static Task<byte[]> RequestAsync(HttpRequestMessage request, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Calls.Add((request.RequestUri, request.Headers.Authorization is not null));
        if (request.Headers.Authorization?.Parameter == "expired")
            throw new HttpRequestException("Expired session", null, HttpStatusCode.Unauthorized);
        if (Response is not null) return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(Response));
        return Task.FromResult("""{"items":[],"hasMore":false}"""u8.ToArray());
    }
}

internal static class PresetClientChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var calls = LauncherData.Calls;
        LauncherAccountClient.CurrentAccessToken = "expired";
        var result = await WorkshopPresetsClient.ListAsync("all", "skuza-oss/vodka", offset: 50);
        check(!result.HasMore && calls.Count == 2 && calls[0].Auth && !calls[1].Auth && calls[0].Uri == calls[1].Uri,
            "expired public session retries the same filtered page anonymously once");

        async Task CheckPrivate(Func<Task> action, string name)
        {
            calls.Clear();
            bool denied = false;
            try { await action(); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized) { denied = true; }
            check(denied && calls.Count == 1 && calls[0].Auth, name);
        }
        await CheckPrivate(() => WorkshopPresetsClient.ListAsync("mine"), "private feeds never retry anonymously");
        await CheckPrivate(() => WorkshopPresetsClient.LikeAsync("test", true), "mutations are never replayed");

        calls.Clear();
        LauncherAccountClient.CurrentAccessToken = "valid";
        await WorkshopPresetsClient.ListAsync("all");
        check(calls.Count == 1 && calls[0].Auth, "valid sessions retain personalized public feeds");
        calls.Clear();
        LauncherData.Response = """{"ok":true,"item":{"id":"test","liked":true,"likes":73,"revision":6}}""";
        var liked = await WorkshopPresetsClient.LikeAsync("test", true);
        check(liked.Likes == 73 && liked.Liked && calls.Count == 1 && calls[0].Uri?.AbsolutePath == "/api/launcher/presets/test/like",
            "like uses the authoritative server count without fetching the catalog");
        LauncherData.Response = """{"ok":true,"item":{"id":"test","liked":false,"likes":0}}""";
        var removed = await WorkshopPresetsClient.LikeAsync("test", false);
        check(!removed.Liked && removed.Likes == 0 && calls.Count == 2, "unlike can return zero without an extra read");
        foreach (string item in new[] { """{"id":"other","liked":false,"likes":5}""", """{"id":"test","liked":true,"likes":1}""",
            """{"id":"test","likes":0}""", """{"id":"test","liked":false}""", """{"id":"test","liked":false,"likes":-1}""" })
        {
            LauncherData.Response = "{\"ok\":true,\"item\":" + item + "}";
            bool rejected = false;
            try { await WorkshopPresetsClient.LikeAsync("test", false); }
            catch (Exception error) when (error is JsonException or InvalidDataException) { rejected = true; }
            check(rejected, "ignore incomplete or mismatched like receipts");
        }
        LauncherData.Response = null;
        LauncherAccountClient.CurrentAccessToken = null;
    }
}
