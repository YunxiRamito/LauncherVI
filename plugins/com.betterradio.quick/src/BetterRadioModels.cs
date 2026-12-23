using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LauncherVI.Plugins;

namespace BetterRadio.Quick;

internal static class Radio
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static string Text(this JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : "";
    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 96 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ':' or '-');
    internal static DateTimeOffset? Time(string? text) =>
        DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.fff'Z'"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    internal static string Image(string? value) =>
        value is { Length: > 0 and <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && Regex.IsMatch(uri.IdnHost, @"\A(?:p[1-8]|s[1-6])\.music\.126\.net\z")
            ? uri.AbsoluteUri : "";

    internal static bool ValidVk(int vk) => vk is >= 48 and <= 57 or >= 66 and <= 90 and not (68 or 81 or 83 or 87)
        or >= 96 and <= 105 or >= 112 and <= 123 or >= 186 and <= 191 or >= 219 and <= 222;
}

internal sealed record Target(string InstallId, string Repo, string Version, string BuildId, int? GamePid)
{
    internal static Target? From(ModBridgeSnapshot? mod) =>
        mod is { InstalledInSelectedRepo: true, HealthStatus: "ready", EnabledInSelectedRepo: true }
        && Radio.ValidId(mod.InstallId) && mod.SelectedVersion.Length is > 0 and <= 128
        && mod.BuildId.Length is > 0 and <= 128 && mod.SelectedRepository.Length <= 128
        && Regex.IsMatch(mod.SelectedRepository, @"\A[A-Za-z0-9._-]+/[A-Za-z0-9._-]+\z")
            ? new(mod.InstallId, mod.SelectedRepository, mod.SelectedVersion, mod.BuildId,
                mod is { IsGameRunning: true, GamePid: > 0 } ? mod.GamePid : null)
            : null;
}

internal sealed record Status(Target Target, string Game, string Station, string Music, string ProfileState,
    string? AccountRevision, string? RunId, string? ObservedAt, JsonElement LastPlay, string? Reason)
{
    public string Label(DateTimeOffset now)
    {
        if (Radio.Time(ObservedAt) is not { } at || at > now || now - at > TimeSpan.FromSeconds(15)) return "unknown";
        if (Station == "error" || Music == "error") return "error";
        if (Game == "stopped" && Station == "not_running" && Music == "stopped" && RunId is null) return "stopped";
        if (Game != "running") return "unknown";
        if (Station == "starting" || Music == "starting") return "starting";
        if (Station != "loaded" || Target.GamePid is not > 0 || !Radio.ValidId(RunId)) return "unknown";
        return Music == "ready" ? "ready" : Music == "stopped" ? "loaded" : "unknown";
    }

    internal string Receipt(PlayRequest play) =>
        Target == play.Target && RunId == play.RunId && AccountRevision == play.AccountRevision &&
        LastPlay.Text("requestId") == play.Id && LastPlay.Text("accountId") == play.AccountId &&
        LastPlay.Text("accountRevision") == play.AccountRevision && LastPlay.Text("playlistId") == play.PlaylistId
            ? LastPlay.Text("state") switch { "queued" => "queued", "playing" => "playing",
                "failed" => "failed", "cancelled" => "cancelled", _ => "unconfirmed" }
            : "unconfirmed";
}

internal sealed record PlayRequest(string Id, Target Target, string RunId, string AccountId,
    string AccountRevision, string PlaylistId);
internal sealed record Account(string AccountId, string Nickname, string? AvatarUrl, bool CanSwitch = false);
internal sealed record Playlist(string PlaylistId, string Name, int? TrackCount, string? CoverUrl = null);
internal sealed record Preference(string Mode, string? PlaylistId);
internal sealed record Hotkey(int Vk, string Label);
internal sealed record Vip(string Type, string? BadgeUrl, string? ExpiresAt, bool Stale);

internal sealed record Card
{
    public string Key { get; } = Guid.NewGuid().ToString("N");
    public string Mode { get; init; } = "observe";
    public Capabilities? Session { get; init; }
    public Status? Status { get; init; }
    public string AccountState { get; init; } = "unknown";
    public Account? Current { get; init; }
    public string Revision { get; init; } = "";
    public Account[] Accounts { get; init; } = [];
    public Playlist[] Playlists { get; init; } = [];
    public Preference? Preference { get; init; }
    public PlayRequest? ConfirmedPlay { get; init; }
    public string PreferenceRevision { get; init; } = "";
    public Hotkey? Hotkey { get; init; }
    public Vip? Vip { get; init; }
    public string Notice { get; init; } = "";
    public bool Has(string method) => Session?.Has(method) == true;
    public bool ShowsHotkey(ModBridgeSnapshot? mod) => Mode == "offline" && Hotkey != null && Has("get_hotkey") &&
        mod is { Busy: false, IsGameRunning: false } && Status is { ProfileState: "available" } &&
        Status.Target == Target.From(mod);

    // Rebuilding an unchanged card closes the open playlist search. TickAsync has already
    // reduced the raw receipt to Notice and ConfirmedPlay. Never suppress a lost heartbeat.
    public bool IsHeartbeatOf(Card previous, DateTimeOffset now) =>
        Mode is "offline" or "attached" && Status is { } current && previous.Status is { } prior &&
        (Mode == "offline" || current.Label(now) != "unknown" && prior.Label(now) == current.Label(now)) &&
        current == (prior with { ObservedAt = current.ObservedAt, LastPlay = current.LastPlay }) &&
        this == (previous with { Status = current });
    public bool CanPlay(DateTimeOffset now) => Mode == "attached" && Has("play_playlist") && Status?.Label(now) == "ready" &&
        Status is { Target.GamePid: > 0, ProfileState: "available" } && Status.AccountRevision == Revision && Current != null;
    public bool CanLogin => Mode is "offline" or "attached" && Radio.ValidId(Revision) &&
        Status is { ProfileState: "available" } && Status.AccountRevision == Revision &&
        ((AccountState == "signed_out" && Current == null && Session?.CanLogin("login") == true) ||
         (AccountState == "ready" && Current != null && Session?.CanLogin("add") == true));
}
