using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LauncherVI;

// Public metadata and a short-lived, separately requested connection are distinct contracts.
internal sealed record MultiplayerListing(string Id, Dictionary<string, string> Name,
    Dictionary<string, string> Summary, Dictionary<string, string> Announcement,
    string[] Repos, int Protocol, int[] Builds, string[] RequiredPacks, string Region,
    string State, int? Players, int? Capacity, string Access, bool Maintenance,
    string[]? Questions = null, Dictionary<string, string>? Rules = null,
    Dictionary<string, string>? Description = null, bool AcceptApplications = false,
    long? ObservedAt = null, JsonElement? Cover = null, JsonElement? Trailer = null,
    JsonElement? Poster = null, JsonElement? Video = null, JsonElement? Background = null,
    JsonElement? Icon = null, [property: JsonPropertyName("presentation")] JsonElement? PresentationData = null,
    JsonElement? CoverSha256 = null, JsonElement? VideoSha256 = null, JsonElement? UrsaFairPlay = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Notices = default)
{
    // Access is independent of uptime. Keep future modes visible, but never infer permission from them.
    public string Access { get; init; } = Access == "public" ? "login" : Access ?? "unknown";
    internal bool SupportsAccess => Access is "login" or "whitelist" or "public";
    public Dictionary<string, string> Announcement { get; init; } = Announcement ?? [];

    internal MultiplayerPresentation Presentation => MultiplayerPresentation.Read(PresentationData);
    internal Uri? IconUri => MultiplayerMedia.ArtworkSource(Icon);
    internal Uri? CoverUri => CoverHash is null ? null : MultiplayerMedia.ArtworkSource(Cover);
    internal Uri? VideoUri => VideoHash is null ? null : MultiplayerMedia.VideoSource(Video);
    internal string? CoverHash => MultiplayerMedia.Digest(CoverSha256);
    internal string? VideoHash => MultiplayerMedia.Digest(VideoSha256);

    // Directory media is optional. It never grants access to the associated server.
    internal MultiplayerMedia Media => new(MultiplayerMedia.Source(Trailer) ?? MultiplayerMedia.Source(Video),
        MultiplayerMedia.Source(Cover) ?? MultiplayerMedia.Source(Poster));

    internal (Uri? Background, Uri? Trailer) OfficialMedia
    {
        get
        {
            if (!IsUrsa) return default;
            var media = Media;
            return (Background is null ? media.Poster : MultiplayerMedia.Source(Background), media.Trailer);
        }
    }

    internal string EffectiveState => Maintenance ? "maintenance" :
        State is "online" or "unknown" && Players >= Capacity ? "full" : State;
    internal bool Joinable => EffectiveState is "online" or "unknown";
    internal bool IsUrsa => Id == "ursa";
    internal bool RequiresUrsa => IsUrsa || RequiredPacks.Contains("community.ursa", StringComparer.OrdinalIgnoreCase);
    internal bool RequiresFairPlay => RequiresUrsa && UrsaFairPlay?.ValueKind == JsonValueKind.True;
    internal bool Accepts(int build) => build is 214 or 215 && (!IsUrsa || build == 214) && Builds.Contains(build);
    internal int[] AllowedBuilds => Builds.Where(Accepts).ToArray();
    internal bool Supported => Protocol == 11 && Builds.Any(Accepts) && Repos.Any(MultiplayerServer.SupportsRepository) &&
        RequiredPacks.All(pack => pack.Equals("community.ursa", StringComparison.OrdinalIgnoreCase));
    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 64 } &&
        id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') && id[0] != '-' && id[^1] != '-';

    internal static string SafeText(string? text) =>
        Regex.Replace((text ?? "").Normalize(NormalizationForm.FormKC),
            @"(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?|[a-zA-Z0-9.-]*[a-zA-Z][a-zA-Z0-9.-]*:\d{1,5}",
            "•••", RegexOptions.NonBacktracking);

    internal static string Local(Dictionary<string, string>? values, string language)
    {
        var text = values?.GetValueOrDefault(language);
        return SafeText(string.IsNullOrWhiteSpace(text) ? values?.GetValueOrDefault("zh-CN") : text);
    }

    internal MultiplayerServer Server(string language) =>
        new(Local(Name, language), "", IsUrsa) { Listing = this };

    internal bool Valid => ValidId(Id) && Name is not null && Summary is not null &&
        !string.IsNullOrWhiteSpace(Local(Name, "zh-CN")) && Protocol > 0 &&
        Repos is { Length: > 0 and <= 64 } && Repos.All(s => !string.IsNullOrWhiteSpace(s)) &&
        Builds is { Length: > 0 and <= 64 } && Builds.All(n => n > 0) &&
        RequiredPacks is { Length: <= 64 } && RequiredPacks.All(s => !string.IsNullOrWhiteSpace(s)) &&
        State is "online" or "unknown" or "maintenance" or "scheduled" or "paused" or "offline" or "full" &&
        Players is not < 0 && Capacity is not <= 0 &&
        Questions is not { Length: > 10 } && (Questions?.All(q => q is { Length: > 0 and <= 200 }) ?? true);

    internal MultiplayerServer Resolve(MultiplayerServer selection, byte[] bytes, int build)
    {
        var response = JsonSerializer.Deserialize<Connection>(bytes, Json);
        if (!ReferenceEquals(selection.Listing, this) || !Joinable || !Supported || !SupportsAccess ||
            response is null || response.Id != Id || response.ServerId != Id || response.Protocol != Protocol ||
            !Accepts(build) || response.Builds?.Contains(build) != true || !MultiplayerServer.IsValidAddress(response.Address) ||
            response.Fingerprint is null || (response.Fingerprint != "" && !Regex.IsMatch(response.Fingerprint, @"\A[a-f0-9]{64}\z")) ||
            response.Ticket is null || response.ExpiresAt is not long expiry || !MultiplayerTicket.Valid(response.Ticket, expiry))
            throw new InvalidDataException();
        return selection with { Address = response.Address, Ticket = new MultiplayerTicket(response.Ticket, expiry) };
    }

    private sealed record Connection(string Id, string ServerId, string Address, string? Fingerprint, int Protocol,
        int[] Builds, string? Ticket, long? ExpiresAt)
    {
        public override string ToString() => nameof(Connection);
    }
    private sealed record DirectoryResponse(int SchemaVersion, MultiplayerListing[] Servers);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 12 };
    internal static MultiplayerListing[] Read(byte[] bytes)
    {
        var result = JsonSerializer.Deserialize<DirectoryResponse>(bytes, Json);
        if (result is not { SchemaVersion: 1, Servers.Length: <= 100 } ||
            result.Servers.Any(s => s is not { Valid: true }) ||
            result.Servers.Select(s => s.Id).Distinct().Count() != result.Servers.Length)
            throw new InvalidDataException();
        return result.Servers;
    }
}

// Keep the profile and server picker in agreement. Missing telemetry is distinct from zero players.
internal readonly record struct MultiplayerPresence(string State, string? Count)
{
    internal static MultiplayerPresence From(MultiplayerListing? listing)
    {
        var state = listing?.EffectiveState ?? "unknown";
        string? count = listing?.Players is int n && state is "online" or "full"
            ? n + (listing.Capacity is int capacity ? "/" + capacity : "") : null;
        return new(state, count);
    }

    internal bool Busy => State is "maintenance" or "paused" or "scheduled";

    internal string Text(Func<string, string> translate, bool highContrast) =>
        Count is not null ? highContrast ? Accessible(translate) : Count :
        Busy || State == "offline" ? translate(State) : "—";

    internal string Accessible(Func<string, string> translate) =>
        Count is null ? translate(State) : translate(State) + " · " + Count;
}

// An older or partially malformed appearance must never remove a server from the directory.
internal sealed record MultiplayerPresentation(string Mode = "text", string Title = "", string Font = "russo",
    int Scale = 100, int FocusX = 50, int FocusY = 50)
{
    internal static MultiplayerPresentation Read(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } json) return new();
        string Text(string key) => json.TryGetProperty(key, out var field) ? MultiplayerMedia.ReadString(field) ?? "" : "";
        int Number(string key, int min, int max, int fallback) =>
            json.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetInt32(out var n) && n >= min && n <= max ? n : fallback;
        var font = Text("font");
        var title = Text("title");
        if (title.Length > 80 || Regex.IsMatch(title.Normalize(NormalizationForm.FormKC),
            @"[<>\p{Cc}\p{Cf}\u2028\u2029]", RegexOptions.NonBacktracking))
            title = "";
        return new(Text("mode") == "icon" ? "icon" : "text", MultiplayerListing.SafeText(title.Trim()),
            font is "racing" or "wide" or "condensed" or "serif" ? font : "russo",
            Number("scale", 60, 140, 100), Number("focusX", 0, 100, 50), Number("focusY", 0, 100, 50));
    }
}

internal sealed record MultiplayerApplication(string ServerId, string Status, string? Reason, long? ExpiresAt,
    long? ReapplyAt, long? UpdatedAt)
{
    internal bool Approved(long now) => Status == "approved" && (ExpiresAt is null || ExpiresAt > now);
    internal bool CanApply(long now) =>
        Status is "none" or "supplement" or "rejected" or "expired" or "revoked" && !(ReapplyAt > now);
}
