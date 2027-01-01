using System.IO;
using System.Text;
using System.Text.Json;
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
    JsonElement? UrsaFairPlay = null)
{
    // Directory media is optional. It never grants access to the associated server.
    internal MultiplayerMedia Media => new(MultiplayerMedia.Source(Trailer) ?? MultiplayerMedia.Source(Video),
        MultiplayerMedia.Source(Cover) ?? MultiplayerMedia.Source(Poster), IsUrsa);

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

    internal bool Valid => ValidId(Id) && Name is not null && Summary is not null && Announcement is not null &&
        !string.IsNullOrWhiteSpace(Local(Name, "zh-CN")) && Protocol > 0 &&
        Repos is { Length: > 0 and <= 64 } && Repos.All(s => !string.IsNullOrWhiteSpace(s)) &&
        Builds is { Length: > 0 and <= 64 } && Builds.All(n => n > 0) &&
        RequiredPacks is { Length: <= 64 } && RequiredPacks.All(s => !string.IsNullOrWhiteSpace(s)) &&
        State is "online" or "unknown" or "maintenance" or "scheduled" or "paused" or "offline" or "full" &&
        Access is "public" or "login" or "whitelist" && Players is not < 0 && Capacity is not <= 0 &&
        Questions is not { Length: > 10 } && (Questions?.All(q => q is { Length: > 0 and <= 200 }) ?? true);

    internal MultiplayerServer Resolve(MultiplayerServer selection, byte[] bytes, int build)
    {
        var response = JsonSerializer.Deserialize<Connection>(bytes, Json);
        if (selection.Listing != this || !Joinable || !Supported || response?.Id != Id ||
            response.Protocol != Protocol || !Accepts(build) || response.Builds?.Contains(build) != true ||
            !MultiplayerServer.IsValidAddress(response.Address) ||
            Access != "public" && (string.IsNullOrWhiteSpace(response.Ticket) ||
                !(response.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) ||
            response.Fingerprint is not (null or "") && !Regex.IsMatch(response.Fingerprint, @"\A[a-f0-9]{64}\z"))
            throw new InvalidDataException();
        return selection with { Address = response.Address, ExpiresAt = response.ExpiresAt };
    }

    private sealed record Connection(string Id, string Address, string? Fingerprint, int Protocol, int[] Builds,
        string? Ticket, long? ExpiresAt);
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

internal sealed record MultiplayerApplication(string ServerId, string Status, string? Reason, long? ExpiresAt,
    long? ReapplyAt, long? UpdatedAt)
{
    internal bool Approved(long now) => Status == "approved" && (ExpiresAt is null || ExpiresAt > now);
    internal bool CanApply(long now) =>
        Status is "none" or "supplement" or "rejected" or "expired" or "revoked" && !(ReapplyAt > now);
}
