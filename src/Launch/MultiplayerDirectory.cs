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
    JsonElement? Poster = null, JsonElement? Video = null, JsonElement? Background = null)
{
    // Optional promotional metadata is independent of joining a server. Older
    // directories send empty strings. Ignore unknown representations.
    internal MultiplayerMedia Media => new(MultiplayerMedia.Source(Trailer) ?? MultiplayerMedia.Source(Video),
        MultiplayerMedia.Source(Cover) ?? MultiplayerMedia.Source(Poster), IsUrsa);
    // Only catalogued Ursa artwork can replace the official page. A dedicated
    // background takes precedence over a remote cover, never the bundled preview.
    internal (Uri? Background, Uri? Trailer) OfficialMedia
    {
        get
        {
            if (!IsUrsa) return default;
            var media = Media;
            return (Background is null ? media.Poster : MultiplayerMedia.Source(Background), media.Trailer);
        }
    }

    internal string EffectiveState => Maintenance ? "maintenance" : State;
    internal bool Joinable => EffectiveState is "online" or "unknown";
    internal bool IsUrsa => Id == "ursa";
    internal bool RequiresUrsa => IsUrsa || RequiredPacks.Contains("community.ursa", StringComparer.OrdinalIgnoreCase);
    internal bool Supported => Protocol == 11 && Builds.Any(n => n is 214 or 215) &&
        RequiredPacks.All(pack => pack.Equals("community.ursa", StringComparison.OrdinalIgnoreCase));
    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 64 } &&
        id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') && id[0] != '-' && id[^1] != '-';

    internal static string SafeText(string? text) =>
        Regex.Replace((text ?? "").Normalize(NormalizationForm.FormKC),
            @"(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?|[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}:\d{1,5}",
            "•••", RegexOptions.NonBacktracking);

    internal static string Local(Dictionary<string, string>? values, string language) =>
        SafeText(values?.GetValueOrDefault(language) ?? values?.GetValueOrDefault("zh-CN"));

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
            response.Protocol != Protocol || !Builds.Contains(build) || response.Builds?.Contains(build) != true ||
            !MultiplayerServer.IsValidAddress(response.Address) ||
            Access != "public" && (string.IsNullOrWhiteSpace(response.Ticket) ||
                !(response.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) ||
            response.Fingerprint is not (null or "") && !Regex.IsMatch(response.Fingerprint, @"\A[a-f0-9]{64}\z"))
            throw new InvalidDataException();
        return selection with { Address = response.Address };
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

internal readonly record struct MultiplayerMedia(Uri? Trailer, Uri? Poster, bool Ursa)
{
    internal bool Available => Trailer is not null || Poster is not null || Ursa;

    internal static Uri? Source(JsonElement? value)
    {
        if (value is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("url", out var link))
            value = link;
        if (value is not { ValueKind: JsonValueKind.String } text || text.GetString() is not { Length: > 0 and <= 2048 } raw ||
            raw.Any(c => char.IsControl(c) || c == '\\') || raw.StartsWith("//", StringComparison.Ordinal)) return null;
        if (raw.StartsWith('/')) raw = "https://vi.ramirinko.top" + raw;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && Trusted(uri) ? uri : null;
    }

    internal static bool Trusted(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.Host is "vi.ramirinko.top" or "vix.ramirinko.top" or "vi.ramirinko.cc";
}

internal sealed record MultiplayerApplication(string ServerId, string Status, string? Reason, long? ExpiresAt,
    long? ReapplyAt, long? UpdatedAt)
{
    internal bool CanApply(long now) =>
        Status is "none" or "supplement" or "rejected" or "expired" or "revoked" && !(ReapplyAt > now);
}
