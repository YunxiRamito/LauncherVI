using System.Text.Json;

namespace BetterRadio.Quick;

/// <summary>Account and page data are published as a single snapshot after revision checks.</summary>
internal sealed class RadioSession(IBetterRadioClient client, string mode = "observe")
{
    internal IBetterRadioClient Client => client;
    internal PlayRequest? LastRequest { get; private set; }
    internal Hotkey? LastHotkey { get; private set; }
    internal int RetryAfterMs { get; private set; }

    // A normal foreground tick only checks the heartbeat. Rebuild the account page
    // on explicit refresh, a new account revision or a change of target/profile.
    internal async Task<Card> TickAsync(Card current, Target? target, CancellationToken ct)
    {
        if (current.Session == null || current.Session != client.Session || current.Status?.Target != target)
            return await ReadAsync(target, ct);
        if (target == null || !current.Has("get_status")) return current;
        RetryAfterMs = 0;
        var next = await Query<Status>("get_status", new { target }, ct);
        if (next?.Target != target) return new() { Notice = "unknown" };
        if (mode != "observe" && next.ProfileState == "available" &&
            (current.Status?.ProfileState != "available" || next.AccountRevision != current.Status?.AccountRevision ||
             current.Has("get_account") && current.Revision.Length == 0))
            return await ReadAsync(target, ct, next);

        if (mode == "observe" || next.ProfileState != "available")
            return new() { Mode = mode, Session = current.Session, Status = next };
        string notice = current.Notice;
        var confirmed = LastRequest ?? current.ConfirmedPlay;
        if (LastRequest is { } play)
        {
            notice = next.Label(DateTimeOffset.UtcNow) == "ready" ? next.Receipt(play) : "unconfirmed";
            if (notice != "queued") LastRequest = null;
        }
        if (confirmed != null && (next.Receipt(confirmed) != "playing" || next.Label(DateTimeOffset.UtcNow) != "ready"))
        {
            confirmed = null;
            if (notice == "playing") notice = "";
        }
        return current with { Status = next, Notice = notice, ConfirmedPlay = confirmed };
    }

    internal async Task<Card> ReadAsync(Target? target, CancellationToken ct, Status? observed = null)
    {
        RetryAfterMs = 0;
        LastHotkey = null;
        if (client.Session is null)
        {
            Reply hello = await client.SendAsync("hello", new { client = "LauncherVI", clientVersion = "2.1.1", contract = "0.2" }, ct);
            if (!hello.Ok) return new() { Notice = ErrorLabel(hello) };
        }
        Card card = new() { Mode = mode, Session = client.Session };
        if (target != null && card.Has("get_status"))
        {
            var status = observed ?? await Query<Status>("get_status", new { target }, ct);
            if (status?.Target != target) return card with { Notice = "unknown" };
            card = card with { Status = status };
            if (status.ProfileState != "available") return card;
        }

        if (mode == "observe") return card;
        if (mode != "offline" && card.Status == null) return card;
        if (mode == "offline" && target?.GamePid == null && card.Status?.Game != "running" && card.Has("get_hotkey"))
        {
            string notice = await ReadKeyAsync(ct);
            card = card with { Hotkey = LastHotkey, Notice = notice };
            if (client.Session == null || notice == "busy") return card;
        }
        if (!card.Has("get_account")) return card;

        Reply result = await client.SendAsync("get_account", new { }, ct);
        if (!result.Ok) return card with { Notice = ErrorLabel(result) };
        string revision = result.Result.Text("accountRevision");
        string state = result.Result.Text("state");
        if (!Radio.ValidId(revision) || (card.Status is { } s && s.AccountRevision != revision))
            return card with { Notice = "changed" };

        if (!result.Result.TryGetProperty("account", out var accountData) ||
            accountData.ValueKind != (state == "ready" ? JsonValueKind.Object : JsonValueKind.Null))
            return card with { Notice = "unknown" };
        Account? account = state == "ready" ? accountData.Deserialize<Account>(Radio.Json) : null;
        if (state == "ready" && !Valid(account) || state is not ("ready" or "signed_out" or "expired"))
            return card with { Notice = "unknown" };
        card = card with { AccountState = state, Revision = revision, Current = account };
        if (card.Has("list_accounts"))
        {
            var list = await Query<AccountList>("list_accounts", new { }, ct);
            if (list != null)
            {
                if (list.AccountRevision != revision || list.ActiveAccountId != account?.AccountId)
                    return new() { Notice = "changed" };
                card = card with { Accounts = list.Accounts.Where(Valid).DistinctBy(a => a.AccountId).ToArray() };
            }
        }
        if (account == null) return card;

        var owner = new { accountId = account.AccountId, accountRevision = revision };
        if (card.Has("get_default_playlist"))
        {
            var saved = await Query<Saved>("get_default_playlist", owner, ct);
            if (saved != null && saved.AccountId == owner.accountId && saved.AccountRevision == revision
                && Radio.ValidId(saved.PreferenceRevision) && (saved.Preference is { Mode: "resume", PlaylistId: null }
                    || saved.Preference is { Mode: "playlist" } pref && Radio.ValidId(pref.PlaylistId)))
                card = card with { Preference = saved.Preference, PreferenceRevision = saved.PreferenceRevision };
        }

        if (card.Has("get_playlists"))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var playlists = new Dictionary<string, Playlist>(StringComparer.Ordinal);
            string? cursor = null;
            bool restarted = false;
            do
            {
                var page = await client.SendAsync("get_playlists", new { owner.accountId, owner.accountRevision, cursor, limit = 20 }, ct);
                if (page.Error == "INVALID_CURSOR" && !restarted)
                {
                    restarted = true;
                    playlists.Clear();
                    seen.Clear();
                    cursor = null;
                    continue;
                }
                if (!page.Ok)
                {
                    if (page.Error == "ACCOUNT_CHANGED") return new() { Notice = "changed" };
                    card = card with { Notice = ErrorLabel(page) };
                    break;
                }
                var decoded = page.Result.Deserialize<Page>(Radio.Json)!;
                if (decoded.AccountId != owner.accountId || decoded.AccountRevision != revision)
                    return new() { Notice = "changed" };
                foreach (var item in decoded.Items)
                    if (Radio.ValidId(item.PlaylistId) && !string.IsNullOrWhiteSpace(item.Name))
                        playlists.TryAdd(item.PlaylistId, item);
                cursor = decoded.NextCursor;
                if (cursor is null) break;
                if (cursor.Length is 0 or > 1024 || !seen.Add(cursor) || seen.Count >= 100)
                {
                    card = card with { Notice = "unknown" };
                    break;
                }
            } while (true);
            card = card with { Playlists = playlists.Values.ToArray() };
        }

        if (card.Has("get_vip"))
        {
            var vip = await client.SendAsync("get_vip", owner, ct);
            if (vip.Error == "ACCOUNT_CHANGED") return new() { Notice = "changed" };
            if (vip.Ok && vip.Result.Text("accountId") == owner.accountId && vip.Result.Text("accountRevision") == revision)
            {
                try { card = card with { Vip = vip.Result.Deserialize<Vip>(Radio.Json) }; }
                catch (JsonException) { /* Badge data is optional. */ }
            }
        }
        if (LastRequest is { } play && card.Status?.Receipt(play) == "playing")
            card = card with { ConfirmedPlay = play };
        return client.Session is null ? new() : card;
    }

    private static bool Valid(Account? account) => account != null &&
        !string.IsNullOrWhiteSpace(account.Nickname) && Radio.ValidId(account.AccountId);
    private sealed record AccountList(string AccountRevision, string? ActiveAccountId, Account[] Accounts);
    private sealed record Page(string AccountRevision, string AccountId, Playlist[] Items, string? NextCursor);
    private sealed record Saved(string AccountRevision, string AccountId, Preference Preference, string PreferenceRevision);

    private async Task<T?> Query<T>(string method, object parameters, CancellationToken ct) where T : class
    {
        var reply = await client.SendAsync(method, parameters, ct);
        if (reply.Ok) return reply.Result.Deserialize<T>(Radio.Json);
        ErrorLabel(reply);
        if (reply.Error == "ACCOUNT_CHANGED") throw new InvalidDataException();
        return null;
    }

    internal string ErrorLabel(Reply reply)
    {
        RetryAfterMs = Math.Max(RetryAfterMs, reply.RetryAfterMs ?? 0);
        return reply.Error switch
        {
            "UNSUPPORTED_VERSION" or "METHOD_NOT_SUPPORTED" => "mismatch",
            "HOTKEY_CONFLICT" => "keyConflict",
            "STATION_NOT_READY" => "selectStation",
            "SETTINGS_CHANGED" or "ACCOUNT_CHANGED" or "RUN_CHANGED" => "changed",
            "BUSY" => "busy",
            "STORAGE_ERROR" => "profileUnavailable",
            "TIMEOUT" or "DISCONNECTED" or "NETWORK_ERROR" or "INTERNAL_ERROR" => "unconfirmed",
            _ => "failed"
        };
    }

    private async Task<string> ReadKeyAsync(CancellationToken ct)
    {
        var reply = await client.SendAsync("get_hotkey", new { }, ct);
        LastHotkey = reply.Ok ? Hotkeys.Read(reply.Result) : null;
        if (!reply.Ok) return ErrorLabel(reply);
        return LastHotkey == null ? "unconfirmed" : "";
    }

    internal async Task<string> SetKeyAsync(Hotkey current, int vk, CancellationToken ct)
    {
        if (mode != "offline" || client.Session is not { } session ||
            !session.Has("get_hotkey") || !session.Has("set_hotkey")) return "unknown";
        if (LastHotkey != current) return "changed";
        if (!Radio.ValidVk(vk)) return "invalidKey";
        if (current.Vk == vk) return "";

        // The helper compares expectedVk under its settings lock. Never retry a write,
        // including when the connection is lost after the helper might have committed.
        RetryAfterMs = 0;
        var reply = await client.SendAsync("set_hotkey", new { expectedVk = current.Vk, vk }, ct);
        if (!reply.Ok)
        {
            string error = ErrorLabel(reply);
            if (error == "unconfirmed" || reply.Error == "SETTINGS_CHANGED") LastHotkey = null;
            if (reply.Error == "SETTINGS_CHANGED" && RetryAfterMs == 0 && client.Session == session)
                await ReadKeyAsync(ct);
            return error;
        }

        LastHotkey = null;
        if (client.Session != session || await ReadKeyAsync(ct) != "" || LastHotkey?.Vk != vk ||
            Hotkeys.Read(reply.Result)?.Vk != vk || reply.Result.Text("applies") != "next_launch")
            return "unconfirmed";
        return "next";
    }

    internal async Task<string> SelectAsync(Card card, string command, string playlistId, DateTimeOffset now, CancellationToken ct)
    {
        if (mode == "observe" || card.Current is null || !Radio.ValidId(card.Revision) ||
            (playlistId != "" && !card.Playlists.Any(p => p.PlaylistId == playlistId))) return "changed";
        string accountId = card.Current.AccountId, accountRevision = card.Revision;
        if (command == "default" && mode == "offline" && card.Mode == mode && card.Has("set_default_playlist") &&
            card.Status is { Game: "stopped", Target.GamePid: null, ProfileState: "available" } &&
            card.Status.AccountRevision == card.Revision && card.Preference != null && Radio.ValidId(card.PreferenceRevision))
        {
            var preference = playlistId == "" ? new Preference("resume", null) : new Preference("playlist", playlistId);
            var saved = await client.SendAsync("set_default_playlist",
                new { accountId, accountRevision, preference, expectedPreferenceRevision = card.PreferenceRevision }, ct);
            if (!saved.Ok) return ErrorLabel(saved);
            var actual = saved.Result.Deserialize<Saved>(Radio.Json);
            return actual?.AccountId == accountId && actual.AccountRevision == accountRevision
                && actual.Preference == preference && Radio.ValidId(actual.PreferenceRevision) ? "next" : "unconfirmed";
        }
        if (mode != "attached" || command is not ("play" or "shuffle") || playlistId == "" || !card.CanPlay(now)) return "unknown";
        var status = card.Status!;
        var play = await client.SendAsync("play_playlist", new
        {
            accountId, accountRevision, playlistId, status.Target, status.RunId,
            mode = command == "play" ? "sequential" : "shuffle"
        }, ct);
        LastRequest = null;
        if (!play.Ok) return ErrorLabel(play);
        var data = play.Result;
        if (data.Text("accountId") != accountId || data.Text("accountRevision") != accountRevision ||
            data.Text("runId") != status.RunId || data.Text("playlistId") != playlistId) return "unconfirmed";
        var state = data.Text("state");
        if (state is not ("queued" or "playing")) return "unconfirmed";
        LastRequest = new(play.Id, status.Target, status.RunId!, accountId, accountRevision, playlistId);
        return state;
    }
}
