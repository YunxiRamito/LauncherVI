using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record WorkshopSave
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string Author { get; init; } = "";
    public string Port { get; init; } = "";
    public string Build { get; init; } = "";
    public string Category { get; init; } = "";
    public string[] Tags { get; init; } = [];
    public string Mission { get; init; } = "";
    public double? Progress { get; init; }
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public string Status { get; init; } = "";
    public string Reason { get; init; } = "";
}

internal static class WorkshopSavesClient
{
    private sealed record Catalog(WorkshopSave[] Items);
    private sealed record Acknowledgement(bool Ok);
    private const string Route = "/api/launcher/saves";
    private static readonly JsonSerializerOptions MetadataJson = new(JsonSerializerDefaults.Web)
    {
        // The result is only sent in a Base64 header. Preserve compact UTF-8 for CJK descriptions.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 96 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string ItemPath(string id, string action) => ValidId(id)
        ? $"/{id}/{action}" : throw new InvalidDataException("Invalid workshop save ID.");

    // Uploads and account operations only go to the primary sign-in site. The
    // existing account transport disables redirects and cookies. Public reads
    // intentionally omit all account credentials.
    private static HttpRequestMessage Request(HttpMethod method, string path, bool account)
    {
        var origin = LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", LauncherAccountClient.DefaultAuthOrigin);
        var request = new HttpRequestMessage(method, new Uri(origin, Route + path));
        if (account)
        {
            var token = LauncherAccountClient.CurrentAccessToken ??
                throw new HttpRequestException("Sign in required.", null, HttpStatusCode.Unauthorized);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return request;
    }

    private static async Task<byte[]> SendAsync(HttpRequestMessage request, int limit, CancellationToken ct)
    {
        using var online = new OnlineOperation(OnlineFeature.Workshop, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(limit >= LauncherSaves.WorkshopPackageLimit ||
            request.Content?.Headers.ContentType?.MediaType == "application/zip" ? 90 : 20));
        return await LauncherData.RequestAsync(request, limit, timeout.Token).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<WorkshopSave>> ListAsync(bool mine, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Get, mine ? "/mine" : "", mine);
        byte[] body = await SendAsync(request, 8 * 1024 * 1024, ct).ConfigureAwait(false);
        var items = JsonSerializer.Deserialize<Catalog>(body, LauncherData.Json)?.Items ??
            throw new InvalidDataException("Invalid workshop save catalog.");
        return items.Where(item => item is not null && ValidId(item.Id) && item.Title is { Length: > 0 } &&
            item.Description is not null && item.Mission is not null && item.Tags is not null &&
            item.Reason is not null && item.Author is not null && item.Port is not null && item.Build is not null &&
            item.Progress is null or >= 0 and <= 100 && (mine || item.Status == "published")).ToList();
    }

    private static async Task ConfirmAsync(HttpRequestMessage request, CancellationToken ct)
    {
        byte[] body = await SendAsync(request, 64 * 1024, ct).ConfigureAwait(false);
        if (JsonSerializer.Deserialize<Acknowledgement>(body, LauncherData.Json)?.Ok != true)
            throw new InvalidDataException("Save request was not acknowledged.");
    }

    private static async Task PostAsync(string path, object fields, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, path, true);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(fields, LauncherData.Json));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        await ConfirmAsync(request, ct).ConfigureAwait(false);
    }

    private static string PublicIdentifier(string? name) =>
        name is { Length: <= 96 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? name : "";

    internal static async Task SubmitAsync(WorkshopSaveShare? slot, string title, string description, string category,
        string[] tags, string? id = null, CancellationToken ct = default)
    {
        if (id is not null)
        {
            if (slot is not null) throw new ArgumentException("Editing only changes metadata.");
            await PostAsync(ItemPath(id, "edit"), new { title, description, category, tags }, ct).ConfigureAwait(false);
            return;
        }
        ArgumentNullException.ThrowIfNull(slot);
        using var request = Request(HttpMethod.Post, "", true);
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        byte[] package = await Task.Run(() => slot.Confirm(settings, ct), ct).ConfigureAwait(false);
        if (!ReferenceEquals(settings, LauncherRuntime.Settings) || repo != settings.Ui.SelectedRepo)
            throw new WorkshopSaveChangedException();
        if (request.Headers.Authorization?.Parameter != LauncherAccountClient.CurrentAccessToken)
            throw new HttpRequestException("Account changed.", null, HttpStatusCode.Unauthorized);
        string port = PublicIdentifier(repo);
        string build = port.Length > 0 ? PublicIdentifier(settings.FindInstalled(repo)?.Version) : "";
        byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new { title, description, category, tags, port, build }, MetadataJson);
        request.Headers.Add("X-Save-Metadata", Convert.ToBase64String(metadata));
        request.Content = new ByteArrayContent(package);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        await ConfirmAsync(request, ct).ConfigureAwait(false);
    }

    internal static Task WithdrawAsync(string id, CancellationToken ct = default) =>
        PostAsync(ItemPath(id, "withdraw"), new { }, ct);

    internal static Task ReportAsync(string id, string reason, CancellationToken ct = default) =>
        PostAsync(ItemPath(id, "report"), new { reason }, ct);

    internal static async Task<WorkshopSaveImport> PrepareAsync(WorkshopSave item, LauncherSettings settings,
        CancellationToken ct = default)
    {
        if (item.Size is <= 0 or > LauncherSaves.WorkshopPackageLimit || item.Sha256 is not { Length: 64 })
            throw new InvalidDataException("Invalid save metadata.");
        var scope = WorkshopSaveScope.Capture(settings);
        using var request = Request(HttpMethod.Get, ItemPath(item.Id, "download"), false);
        byte[] bytes = await SendAsync(request, LauncherSaves.WorkshopPackageLimit, ct).ConfigureAwait(false);
        if (item.Size != bytes.Length) throw new InvalidDataException("Invalid save size.");
        return await Task.Run(() => LauncherSaves.StageWorkshopSaveAsync(bytes, item.Sha256, settings, ct, scope), ct)
            .ConfigureAwait(false);
    }
}
