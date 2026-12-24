using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record WorkshopPreset(
    string Id, string Title, string Description, string Author, string Category,
    int Revision, int Likes, bool Liked, bool Favorited, bool Mine,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string Status, PresetData Data);

internal sealed record PresetPage(WorkshopPreset[] Items, bool HasMore);

internal static class WorkshopPresetsClient
{
    private const string Route = "/api/launcher/presets";
    private const int UploadLimit = 64 * 1024;
    private sealed record Acknowledgement(bool Ok);
    private sealed record LikeReceipt(bool Ok, LikeState? Item);
    internal sealed record LikeState(string Id, [property: System.Text.Json.Serialization.JsonRequired] bool Liked,
        [property: System.Text.Json.Serialization.JsonRequired] int Likes);
    private static readonly JsonSerializerOptions UploadJson = new(JsonSerializerDefaults.Web)
    {
        // The payload goes straight to a JSON API. Count the same UTF-8 bytes the server receives.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 96 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool ValidItem(WorkshopPreset? item, string scope) =>
        item is { Revision: > 0, Likes: >= 0, Title.Length: > 0 and <= 120,
            Description.Length: <= 1000, Author: not null, Data: { SchemaVersion: 1,
            RepositoryId.Length: > 0 and <= 256, GameVersion.Length: > 0 and <= 256,
            EndpointId.Length: > 0 and <= 128, Settings.Count: > 0 and <= 1024 } } &&
        ValidId(item.Id) && item.Category is "general" or "performance" or "graphics" or "controls" or "other" &&
        (item.Status == "published" || scope == "mine" && item.Mine && item.Status == "hidden") &&
        (scope != "mine" || item.Mine) && (scope != "favorites" || item.Favorited) &&
        item.Data.Settings.All(pair => pair.Key.Length is > 0 and <= 256 && pair.Value is { Length: <= 512 });

    private static async Task<byte[]> SendAsync(string path, bool requireAccount, object? body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // User-generated content is scoped to the account service. Never replay a mutation on a mirror.
        var origin = LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", LauncherAccountClient.DefaultAuthOrigin);
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(origin, Route + path));
        if (LauncherAccountClient.CurrentAccessToken is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        else if (requireAccount)
            throw new HttpRequestException("Sign in required.", null, HttpStatusCode.Unauthorized);

        if (body != null)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body, UploadJson);
            if (bytes.Length > UploadLimit)
                throw new HttpRequestException("Preset too large.", null, HttpStatusCode.RequestEntityTooLarge);
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var online = new OnlineOperation(OnlineFeature.Workshop, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        int limit = body == null ? 4 * 1024 * 1024 : 128 * 1024;
        try
        {
            return await LauncherData.RequestAsync(request, limit, timeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized &&
            !requireAccount && body is null && request.Headers.Authorization is not null)
        {
            // The public feed also accepts anonymous reads if a session expired during browsing.
            using var guest = new HttpRequestMessage(HttpMethod.Get, request.RequestUri);
            return await LauncherData.RequestAsync(guest, limit, timeout.Token).ConfigureAwait(false);
        }
    }

    internal static async Task<PresetPage> ListAsync(string scope, string? repositoryId = null,
        string? gameVersion = null, string? q = null, int offset = 0, CancellationToken ct = default,
        string? category = null, string? endpointId = null)
    {
        string path = scope switch
        {
            "all" => "",
            "mine" => "/mine",
            "favorites" => "/favorites",
            _ => throw new ArgumentOutOfRangeException(nameof(scope)),
        };
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var query = new List<string> { FormattableString.Invariant($"offset={offset}") };
        void Filter(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                query.Add(name + "=" + Uri.EscapeDataString(value.Trim()));
        }
        Filter("repositoryId", repositoryId);
        Filter("gameVersion", gameVersion);
        Filter("q", q);
        Filter("category", category);
        Filter("endpointId", endpointId);
        byte[] bytes = await SendAsync(path + "?" + string.Join("&", query), scope != "all", null, ct)
            .ConfigureAwait(false);
        var page = JsonSerializer.Deserialize<PresetPage>(bytes, LauncherData.Json);
        if (page?.Items is not { Length: <= 50 } || page.HasMore && page.Items.Length == 0 ||
            !page.Items.All(item => ValidItem(item, scope)))
            throw new InvalidDataException("Invalid workshop preset catalog.");
        return page;
    }

    private static async Task SubmitAsync(string? id, string action, object body, CancellationToken ct)
    {
        if (action.Length > 0 && !ValidId(id))
            throw new InvalidDataException("Invalid workshop preset ID.");
        var path = action.Length == 0 ? "" : $"/{id}/{action}";
        byte[] bytes = await SendAsync(path, true, body, ct).ConfigureAwait(false);
        if (JsonSerializer.Deserialize<Acknowledgement>(bytes, LauncherData.Json)?.Ok != true)
            throw new InvalidDataException("Preset request was not acknowledged.");
    }

    internal static Task PublishAsync(string title, string description, string category, PresetData data,
        WorkshopPreset? update = null, CancellationToken ct = default) =>
        update == null
            ? SubmitAsync(null, "", new { title, description, category, data }, ct)
            : SubmitAsync(update.Id, "update", new { title, description, category, data, update.Revision }, ct);

    internal static Task DeleteAsync(WorkshopPreset item, CancellationToken ct = default) =>
        SubmitAsync(item.Id, "delete", new { item.Revision }, ct);

    internal static async Task<LikeState> LikeAsync(string id, bool enabled, CancellationToken ct = default)
    {
        if (!ValidId(id)) throw new InvalidDataException("Invalid workshop preset ID.");
        byte[] bytes = await SendAsync($"/{id}/like", true, new { enabled }, ct).ConfigureAwait(false);
        var receipt = JsonSerializer.Deserialize<LikeReceipt>(bytes, LauncherData.Json);
        if (receipt is not { Ok: true, Item: { Likes: >= 0 } state } || state.Id != id || state.Liked != enabled)
            throw new InvalidDataException("Invalid preset like receipt.");
        return state;
    }

    internal static Task FavoriteAsync(string id, bool enabled, CancellationToken ct = default) =>
        SubmitAsync(id, "favorite", new { enabled }, ct);

    internal static Task ReportAsync(string id, CancellationToken ct = default) =>
        SubmitAsync(id, "report", new { }, ct);
}
