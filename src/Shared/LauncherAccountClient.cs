using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record LauncherAccount(string Username, string Nickname, string Avatar, string[] RankTags)
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long Uid { get; init; }
    public LauncherDanmakuStyle? DanmakuStyle { get; init; }
}

internal sealed record LauncherAccountPreferencesResponse(string[] Colors, string[] RankTags, string[]? Bundles, LauncherAccountPreferences Preferences);
internal sealed record LauncherAccountPreferences(string Color, string[]? RankTags);
internal sealed record LauncherPreferenceSaveResponse(LauncherAccountPreferences Preferences, LauncherDanmakuStyle DanmakuStyle);

internal sealed record LauncherDanmakuStyle(string Id, string Accent, bool Limited)
{
    internal string? LabelKey => Id switch
    {
        "default" => "styleDefault", "mint" => "styleMint", "sky" => "styleSky", "rose" => "styleRose",
        "lemon" => "styleLemon", "star-scout" => "styleStarScout", "owner-red" => "styleRed",
        "admin-teal" => "styleAdminBlue", "moderator-teal" => "styleModeratorViolet", "hatsune-green" => "styleMiku",
        "gold" => "styleGold", "orange" => "styleOrange", "kotori-red" => "styleKotoriRed",
        "vice-city-pink" => "styleViceCityPink", _ => null
    };

    internal bool IsValid => LabelKey is not null && LauncherPalette.TryParseColor(Accent, out _) &&
        (Id != "vice-city-pink" || Limited && Accent.Equals("#F4A1C0", StringComparison.OrdinalIgnoreCase));
}

internal sealed class LauncherAuthorizationDeniedException : Exception { }
internal sealed class LauncherAuthorizationFailedException : Exception { }
internal sealed class LauncherAuthorizationUnavailableException : Exception { }


public sealed record LauncherPreferenceOption(string Id, string Label);
internal sealed class LauncherAccountPreferenceSelection(string color, string[]? rankTags) : EventArgs
{
    internal string Color { get; } = color;
    internal string[]? RankTags { get; } = rankTags;
}

internal static class LauncherPreferenceLabels
{
    internal static string Color(string id) => id switch
    {
        "default" => "styleDefault", "mint" => "styleMint", "sky" => "styleSky", "rose" => "styleRose",
        "lemon" => "styleLemon", "star-scout" => "styleStarScout", "owner-red" => "styleRed",
        "admin-teal" => "styleAdminBlue", "moderator-teal" => "styleModeratorViolet", "hatsune-green" => "styleMiku",
        "gold" => "styleGold", "orange" => "styleOrange", "kotori-red" => "styleKotoriRed", "vice-city-pink" => "styleViceCityPink", _ => "styleUnavailable"
    };
    internal static bool IsTitle(string id) => Title(id) != "accountNoRank";

    internal static string Title(string id) => id switch
    {
        "owner" => "rankOwner", "admin" => "rankAdmin", "moderator" => "rankModerator", "sponsor" => "rankSponsor",
        "star-scout" => "rankStarScout", "vice-city" => "rankViceCity", _ => "accountNoRank"
    };
    internal static string? Bundle(string id) => id switch
    {
        "star-scout" => "bundleStarScout", "vice-city" => "bundleViceCity", _ => null
    };
}

internal enum LauncherRenewalOutcome
{
    Renewed,
    Rejected,
    TransientFailure,
}

internal static class LauncherAccountClient
{
    private const string CallbackPath = "/launcher/callback";
    private const int MaxRequestBytes = 8192;

    /// <summary>
    /// 站点 <c>api/_danmaku-appearance.js</c> 的 <c>accents</c> 表。<c>GET /api/launcher/preferences</c> 只回
    /// <c>preferences.color</c>（颜色 id），不回 accent / limited，所以这里按同一张表还原一份
    /// <see cref="LauncherDanmakuStyle"/>：插件里改了弹幕颜色之后，启动器这边的账号色块与账号主题色也能
    /// 跟着换，而不是等到重新登录。<c>vice-city-pink</c> 用站点值 <c>#F4A1C0</c>（<see cref="LauncherDanmakuStyle.IsValid"/>
    /// 认的就是它；本地调色板的 <c>#FF5C9D</c> 是"启动器强调色"的取值，两者不能混用）。
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> DanmakuStyleAccents =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["default"] = "#D8D0E7",
            ["mint"] = "#A9E7C1",
            ["sky"] = "#A8D5FF",
            ["rose"] = "#DFB6E4",
            ["lemon"] = "#D7E69B",
            ["star-scout"] = "#D65BFF",
            ["owner-red"] = "#ECA2B2",
            ["admin-teal"] = "#6F98BD",
            ["moderator-teal"] = "#A28AB5",
            ["hatsune-green"] = "#39C5BB",
            ["gold"] = "#F4CB7D",
            ["orange"] = "#ED9E65",
            ["kotori-red"] = "#C83E5B",
            ["vice-city-pink"] = "#F4A1C0",
        };

    /// <summary>
    /// 由一份 <c>GET /api/launcher/preferences</c> 的结果还原账号弹幕样式（颜色 id → accent / limited）。
    /// 认不出的 id 返回 null：宁可不改样式，也不把一份猜出来的颜色写进账号主题。
    /// </summary>
    internal static LauncherDanmakuStyle? StyleFromPreferences(LauncherAccountPreferencesResponse result)
    {
        string? id = result.Preferences.Color;
        if (id is not { Length: > 0 } || !DanmakuStyleAccents.TryGetValue(id, out string? accent))
            return null;
        var style = new LauncherDanmakuStyle(id, accent, id == "vice-city-pink");
        return style.IsValid ? style : null;
    }
    // 站点 `_launcher-auth.js` 的 LAUNCHER_TOKEN_TTL_MS：令牌 12 小时有效。
    // 响应里的 expiresIn 才是权威值；老部署（只回 profile）连令牌都没有，更不会给这个字段，
    // 那种情况下发的令牌是估算出来的，注释即依据，不再另设开关。
    private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromHours(12);
    // 剩余不到这个时间就静默续期，不打扰玩家。一次续期换一整段新的 12 小时。
    internal static readonly TimeSpan RenewalLeadTime = TimeSpan.FromHours(1);
    internal static TimeSpan RefreshGracePeriod => LauncherAccountSession.RefreshGracePeriod;
    private static string? _accessToken;
    private static DateTimeOffset? _expiresAt;
    // 令牌与到期时刻要成对读写（续期会同时换掉两者），改动都在这把锁里。
    private static readonly object SessionLock = new();
    private static readonly Regex AuthorizationValue = new(@"\A[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant);

    internal static bool CanEditPreferences => Volatile.Read(ref _accessToken) is not null;

    static LauncherAccountClient()
    {
        LauncherAuth.TokenProvider = static () => CurrentAccessToken;
    }

    /// <summary>宿主内部读当前令牌（绝不暴露给插件、绝不写日志），用于并发 401 去重。</summary>
    internal static string? CurrentAccessToken => Volatile.Read(ref _accessToken);

    /// <summary>令牌到期时刻（UTC）。没有令牌、或老会话文件没记这一项时为 null。</summary>
    internal static DateTimeOffset? TokenExpiresAt
    {
        get
        {
            lock (SessionLock)
                return Volatile.Read(ref _accessToken) is null ? null : _expiresAt;
        }
    }

    /// <summary>离到期还有多久；未知有效期按 12 小时估算，已过期返回负数。</summary>
    internal static TimeSpan? TokenRemaining => TokenExpiresAt is { } expiresAt ? expiresAt - DateTimeOffset.UtcNow : null;

    /// <summary>令牌缺失 / 已过期 / 剩余时间不足 <see cref="RenewalLeadTime"/>：该走一次静默续期。</summary>
    internal static bool TokenNeedsRenewal => TokenRemaining is not { } remaining || remaining < RenewalLeadTime;

    internal static bool IsTokenWithinRefreshGrace(DateTimeOffset? expiresAt, DateTimeOffset nowUtc) =>
        LauncherAccountSession.IsTokenWithinRefreshGrace(expiresAt, nowUtc);

    internal static bool ShouldKeepSessionOnRestore(
        LauncherRenewalOutcome outcome,
        bool hasToken,
        DateTimeOffset? expiresAt,
        DateTimeOffset nowUtc) =>
        LauncherAccountSession.ShouldKeepSessionOnRestore(outcome, hasToken, expiresAt, nowUtc);

    internal static string DescribeMissingTokenLog(string? clearedReason) =>
        LauncherAccountSession.DescribeMissingTokenLog(clearedReason);

    internal static async Task<LauncherAccount> SignInAsync(string language, string returnText, string returnLinkText, CancellationToken cancellation,
        Action<Uri> authorizationPageReady)
    {
        var origin = LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", "https://console.vi.ramirinko.top");
        await EnsureAuthorizationEndpointAsync(origin, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(backlog: 4);
        var authority = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var redirectUri = $"http://{authority}{CallbackPath}";
        var url = new Uri(origin, $"/launcher/authorize?redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&state={state}&code_challenge={challenge}&lang={Uri.EscapeDataString(language)}");
        // Bind the loopback listener before the desktop shows the URL or launches the browser.
        authorizationPageReady(url);

        string code;
        try
        {
            code = await WaitForBrowserAsync(listener, authority, state, returnText, returnLinkText, language, cancellation).ConfigureAwait(false);
        }
        finally
        {
            listener.Stop();
        }

        using var exchange = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/launcher/auth/token"))
        {
            Content = JsonContent.Create(new { code, codeVerifier = verifier, redirectUri })
        };
        using var tokenTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        tokenTimeout.CancelAfter(TimeSpan.FromSeconds(12));
        byte[] bytes;
        try
        {
            bytes = await LauncherData.RequestAsync(exchange, 112 * 1024, tokenTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("The website did not finish the code exchange.");
        }
        var exchangeResult = JsonSerializer.Deserialize<ProfileResponse>(bytes, LauncherData.Json);
        var account = exchangeResult?.Profile;
        // The deployed profile-only exchange predates the optional preferences API.
        if (exchangeResult is null || (exchangeResult.AccessToken is { } token &&
            (string.IsNullOrWhiteSpace(token) || token.Length > 64)))
            throw new InvalidDataException("Invalid launcher authorization response.");
        if (account is null || string.IsNullOrWhiteSpace(account.Username) || account.Username.Length > 80 ||
            account.Nickname is null || account.Nickname.Length > 128 || account.Uid <= 0 ||
            account.RankTags is not { Length: <= 6 })
            throw new InvalidDataException("Invalid launcher account profile.");
        cancellation.ThrowIfCancellationRequested();
        // 关掉启动器不再等于退出登录：把令牌、到期时刻与资料存下来，下次启动直接续用。
        var signedIn = account.DanmakuStyle is { IsValid: true } ? account : account with { DanmakuStyle = null };
        DateTimeOffset? expiresAt = exchangeResult.AccessToken is null ? null : ResolveExpiry(exchangeResult.ExpiresIn);
        SetToken(exchangeResult.AccessToken, expiresAt);
        LauncherAccountSession.Save(exchangeResult.AccessToken, signedIn, expiresAt);
        return signedIn;
    }

    /// <summary>
    /// 站点给的 <c>expiresIn</c>（秒）是权威值；老部署或不带该字段时按
    /// <see cref="DefaultTokenLifetime"/> 估算 —— 注释就是这段估算的依据。
    /// </summary>
    private static DateTimeOffset ResolveExpiry(long? expiresInSeconds) =>
        expiresInSeconds is > 0 and <= 30L * 24 * 60 * 60
            ? DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds.Value)
            : DateTimeOffset.UtcNow + DefaultTokenLifetime;

    private static void SetToken(string? token, DateTimeOffset? expiresAt)
    {
        lock (SessionLock)
        {
            Volatile.Write(ref _accessToken, string.IsNullOrWhiteSpace(token) ? null : token);
            _expiresAt = string.IsNullOrWhiteSpace(token) ? null : expiresAt;
            LauncherAuth.TokenProvider = static () => CurrentAccessToken;
        }
    }

    internal static async Task<Uri> GetPersonalCenterUriAsync(string language, CancellationToken cancellation)
    {
        var origin = LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", "https://console.vi.ramirinko.top");
        var fallback = new Uri(origin, "/admin/#/account/profile");
        if (!CanEditPreferences)
            return fallback;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var request = AuthorizedRequest(HttpMethod.Post, "/api/launcher/auth/browser-ticket");
            request.Content = JsonContent.Create(new { lang = language });
            byte[] payload = await LauncherData.RequestAsync(request, 1024, timeout.Token).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<BrowserTicketResponse>(payload, LauncherData.Json);
            if (result?.Ticket is { } ticket && AuthorizationValue.IsMatch(ticket))
            {
                // Fixed host and path; only the disposable ticket may cross into the browser (in a fragment, never a query).
                return new Uri(origin, $"/launcher/personal#ticket={ticket}&lang={Uri.EscapeDataString(language)}");
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is LauncherAuthorizationUnavailableException or HttpRequestException or IOException or InvalidDataException or JsonException) { }
        return fallback;
    }


    internal static async Task<LauncherAccountPreferencesResponse> GetPreferencesAsync(CancellationToken cancellation)
    {
        using var request = AuthorizedRequest(HttpMethod.Get, "/api/launcher/preferences");
        using var response = await LauncherData.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<LauncherAccountPreferencesResponse>(LauncherData.Json, cancellation).ConfigureAwait(false);
        if (result is null || result.Colors is not { Length: > 0 and <= 32 } || result.RankTags is not { Length: <= 6 } ||
            result.Bundles is { Length: > 32 } || result.Preferences is null ||
            !result.Colors.Contains(result.Preferences.Color, StringComparer.Ordinal))
            throw new InvalidDataException("Invalid launcher account preferences.");
        // Older services omit this field; future bundle IDs should not prevent
        // saving the existing title and color choices on this client.
        return result with { Bundles = result.Bundles?.Where(id => LauncherPreferenceLabels.Bundle(id) is not null)
            .Distinct(StringComparer.Ordinal).ToArray() };
    }

    internal static async Task<LauncherPreferenceSaveResponse> SavePreferencesAsync(string color, string[]? rankTags, CancellationToken cancellation)
    {
        using var request = AuthorizedRequest(HttpMethod.Put, "/api/launcher/preferences");
        request.Content = JsonContent.Create(new { color, rankTags });
        using var response = await LauncherData.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<LauncherPreferenceSaveResponse>(LauncherData.Json, cancellation).ConfigureAwait(false);
        if (result?.DanmakuStyle is not { IsValid: true }) throw new InvalidDataException("Invalid saved launcher appearance.");
        return result;
    }

    internal static async Task RevokeAsync()
    {
        // 显式退出（或服务端拒绝）才清本地会话；关窗口不再走这里。
        LauncherAccountSession.Clear();
        string? token;
        lock (SessionLock)
        {
            token = _accessToken;
            SetToken(null, null);
        }
        if (token is null) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", "https://console.vi.ramirinko.top"), "/api/launcher/auth/revoke"));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var response = await LauncherData.Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException) { }
    }

    private static HttpRequestMessage AuthorizedRequest(HttpMethod method, string path)
    {
        var token = Volatile.Read(ref _accessToken) ?? throw new LauncherAuthorizationUnavailableException();
        var request = new HttpRequestMessage(method, new Uri(LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", "https://console.vi.ramirinko.top"), path));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task EnsureAuthorizationEndpointAsync(Uri origin, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/launcher/authorize.css"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await LauncherData.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new LauncherAuthorizationUnavailableException();
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/css")
                throw new LauncherAuthorizationFailedException();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("The website did not respond to the authorization availability check.");
        }
    }

    internal static async Task<bool> OpenAuthorizationPageAsync(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        bool secure = uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps;
        bool localDevelopment = uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1";
        if (!secure && !localDevelopment)
            throw new InvalidOperationException("The authorization page must use HTTPS or the configured loopback development host.");

        return await Windows.System.Launcher.LaunchUriAsync(uri);
    }

    private static async Task<string> WaitForBrowserAsync(TcpListener listener, string authority, string state,
        string returnText, string returnLinkText, string language, CancellationToken cancellation)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellation).ConfigureAwait(false);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            using NetworkStream stream = client.GetStream();

            (bool Valid, string? Code, bool Denied) callback;
            try
            {
                var headers = await ReadHeadersAsync(stream, attempt.Token).ConfigureAwait(false);
                callback = ParseCallback(headers, authority, state);
            }
            catch (IOException) { continue; }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { continue; }

            try
            {
                await ReplyAsync(stream, callback.Valid, callback.Code is not null, returnText, returnLinkText, language, attempt.Token)
                    .ConfigureAwait(false);
            }
            catch (IOException) { /* The browser may close the tab after delivering the callback. */ }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }

            if (!callback.Valid)
                continue;
            if (callback.Denied)
                throw new LauncherAuthorizationDeniedException();
            if (callback.Code is not null)
                return callback.Code;
            throw new LauncherAuthorizationFailedException();
        }
    }

    private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken cancellation)
    {
        byte[] buffer = new byte[MaxRequestBytes];
        int total = 0;
        while (total < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(total), cancellation).ConfigureAwait(false);
            if (count == 0)
                break;
            int end = buffer.AsSpan(0, total += count).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
                return Encoding.ASCII.GetString(buffer, 0, end);
        }
        return "";
    }

    private static (bool Valid, string? Code, bool Denied) ParseCallback(string headers, string authority, string state)
    {
        var lines = headers.Split("\r\n", StringSplitOptions.None);
        const string requestStart = "GET " + CallbackPath + "?";
        const string requestEnd = " HTTP/1.1";
        if (!lines[0].StartsWith(requestStart, StringComparison.Ordinal) ||
            !lines[0].EndsWith(requestEnd, StringComparison.Ordinal))
            return default;

        var host = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (host.Length != 1 || !host[0][5..].Trim().Equals(authority, StringComparison.Ordinal))
            return default;

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in lines[0][requestStart.Length..^requestEnd.Length].Split('&'))
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0 || !parameters.TryAdd(pair[..separator], pair[(separator + 1)..]))
                return default;
        }
        if (parameters.Count != 2 || !parameters.TryGetValue("state", out string? receivedState) ||
            !AuthorizationValue.IsMatch(receivedState) || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(state), Encoding.ASCII.GetBytes(receivedState)))
            return default;

        if (parameters.TryGetValue("code", out string? code) && AuthorizationValue.IsMatch(code))
            return (true, code, false);
        if (parameters.TryGetValue("error", out string? error) && error is
            "access_denied" or "invalid_request" or "unauthorized_client" or "unsupported_response_type" or
            "invalid_scope" or "server_error" or "temporarily_unavailable")
            return (true, null, error == "access_denied");
        return default;
    }

    private static async Task ReplyAsync(NetworkStream stream, bool valid, bool approved, string returnText,
        string returnLinkText, string language, CancellationToken cancellation)
    {
        string status = valid ? "200 OK" : "400 Bad Request";
        string nonce = Base64Url(RandomNumberGenerator.GetBytes(16));
        string label = WebUtility.HtmlEncode(valid ? returnText : "Invalid Launcher VI callback.");
        string stateClass = approved ? "success" : valid ? "pending" : "error";
        string icon = approved ? "✓" : valid ? "…" : "!";
        // The scheme only brings the launcher to the foreground. No callback data goes in the link.
        string link = valid ? $"<a class=\"action\" href=\"{LauncherProtocol.ReturnLink}\">{WebUtility.HtmlEncode(returnLinkText)}</a>" : string.Empty;
        string script = approved ? $"<script nonce=\"{nonce}\">window.location.replace('{LauncherProtocol.ReturnLink}');</script>" : string.Empty;
        string style = ":root{color-scheme:dark;font-family:Segoe UI,system-ui,sans-serif;background:#090d16;color:#f7f8fc}*{box-sizing:border-box}body{margin:0;min-height:100vh;display:grid;place-items:center;padding:24px;background:radial-gradient(circle at 15% 10%,#1f3158 0,#111a2c 34%,#090d16 72%)}main{width:min(100%,480px);position:relative;overflow:hidden;border:1px solid #34415b;border-radius:22px;background:rgba(18,25,41,.94);box-shadow:0 24px 70px #0008;animation:rise .5s cubic-bezier(.2,.8,.2,1)}main:before{content:\"\";display:block;height:5px;background:linear-gradient(90deg,#76b8ff,#b58cff,#ef8fb4)}.inner{padding:38px 36px 34px;text-align:center}.brand{display:inline-flex;align-items:center;gap:10px;color:#dbe6ff;font-weight:700;letter-spacing:.08em;font-size:14px;text-transform:uppercase}.mark{width:34px;height:34px;display:grid;place-items:center;border-radius:11px;background:linear-gradient(135deg,#78baff,#967cff);color:white;font-weight:800;box-shadow:0 8px 24px #6f9dff55}.status{width:72px;height:72px;margin:28px auto 20px;display:grid;place-items:center;border-radius:50%;font-size:40px;font-weight:700;color:#fff;background:#34415b}.success .status{background:#2c9b7a}.pending .status{background:#b97938}.error .status{background:#b24c65}h1{margin:0;font-size:25px;line-height:1.25;letter-spacing:-.02em}p{margin:14px 0 0;color:#b8c2d6;line-height:1.65;font-size:15px}.action{display:inline-flex;align-items:center;justify-content:center;margin-top:28px;min-height:46px;padding:0 22px;border-radius:13px;color:white;text-decoration:none;font-weight:700;background:linear-gradient(110deg,#5e9fff,#9576ef);box-shadow:0 10px 26px #628fff3d;transition:transform .2s ease,box-shadow .2s ease,filter .2s ease}.action:hover,.action:focus-visible{transform:translateY(-2px);filter:brightness(1.08);box-shadow:0 14px 32px #628fff66}.action:focus-visible{outline:3px solid #c7d8ff;outline-offset:3px}.hint{margin-top:18px;color:#7f8da8;font-size:12px}@keyframes rise{from{opacity:0;transform:translateY(14px)}to{opacity:1;transform:translateY(0)}}@media(max-width:520px){body{padding:16px}.inner{padding:32px 24px 28px}main{border-radius:18px}}@media(prefers-reduced-motion:reduce){*,*:before,*:after{animation:none!important;transition:none!important}}";
        string bodyHtml = $"<!doctype html><html lang=\"{WebUtility.HtmlEncode(language)}\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><meta name=\"referrer\" content=\"no-referrer\"><title>Launcher VI</title><style nonce=\"{nonce}\">{style}</style></head><body><main class=\"{stateClass}\" aria-live=\"polite\"><div class=\"inner\"><div class=\"brand\"><span class=\"mark\">VI</span><span>Launcher VI</span></div><div class=\"status\" aria-hidden=\"true\">{icon}</div><h1>{label}</h1>{link}</div></main>{script}</body></html>";
        byte[] body = Encoding.UTF8.GetBytes(bodyHtml);
        string scriptPolicy = approved ? $"script-src 'nonce-{nonce}'; " : string.Empty;
        string csp = $"default-src 'none'; style-src 'nonce-{nonce}'; {scriptPolicy}frame-ancestors 'none'";
        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
            $"Content-Security-Policy: {csp}\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, cancellation).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellation).ConfigureAwait(false);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record ProfileResponse(LauncherAccount Profile, string? AccessToken, long? ExpiresIn);
    private sealed record RenewalResponse(string? AccessToken, long? ExpiresIn);
    private sealed record BrowserTicketResponse(string? Ticket);

    /// <summary>启动时把上次落盘的资料与令牌读回来（没有或解不开返回 null）。</summary>
    internal static LauncherStoredSession? LoadStoredSession() => LauncherAccountSession.Load();

    /// <summary>把会话里的令牌接回内存（没有令牌就什么都不做，资料由调用方处理）。</summary>
    internal static void ResumeStoredToken(LauncherStoredSession stored) => SetToken(stored.Token, stored.ExpiresAt);

    /// <summary>
    /// 静默续期：用当前令牌换一枚新的，全程不弹网页、不弹提示。
    /// <para>
    /// 站点是 <c>POST /api/launcher/auth/refresh</c>（Bearer，无 cookie / 无 Origin），
    /// 返回 <c>{ accessToken, expiresIn }</c>；旧令牌在服务端被这次调用消耗掉。站点还没部署
    /// 新接口时它会返回 404/405，令牌被撤掉或账号被禁用时返回 401 —— 这三种都只是"续不上"，
    /// 不是崩溃，调用方据此回到未登录即可。
    /// </para>
    /// 日志只写"已续期，剩余 N 小时"，绝不写令牌本身或其任何片段。
    /// </summary>
    internal static async Task<bool> RenewAsync(LauncherAccount profile, CancellationToken cancellation) =>
        await RenewWithOutcomeAsync(profile, cancellation).ConfigureAwait(false) == LauncherRenewalOutcome.Renewed;

    /// <summary>
    /// 静默续期并区分「服务端明确拒绝」与「临时网络抖动」：
    /// 401/403/404/405 才返回 <see cref="LauncherRenewalOutcome.Rejected"/>（调用方应退出登录态）；
    /// 超时 / 断网 / 5xx 返回 <see cref="LauncherRenewalOutcome.TransientFailure"/>（保留登录态稍后再试）。
    /// </summary>
    internal static async Task<LauncherRenewalOutcome> RenewWithOutcomeAsync(LauncherAccount profile, CancellationToken cancellation)
    {
        if (Volatile.Read(ref _accessToken) is not { } token)
            return LauncherRenewalOutcome.Rejected;

        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", "https://console.vi.ramirinko.top"), "/api/launcher/auth/refresh"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        byte[] payload;
        try
        {
            payload = await LauncherData.RequestAsync(request, 8 * 1024, timeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized
                                                     or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                                                     or HttpStatusCode.Forbidden)
        {
            LauncherLog.Write("account", error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                ? "站点没有续期接口，令牌到期后需要重新登录"
                : "续期被站点拒绝（令牌已失效或账号不可用），需要重新登录");
            return LauncherRenewalOutcome.Rejected;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            LauncherLog.Write("account", "续期请求超时，稍后再试");
            return LauncherRenewalOutcome.TransientFailure;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or SocketException)
        {
            LauncherLog.Write("account", $"续期遇到临时网络异常，保留登录状态稍后重试：{error.GetType().Name} — {error.Message}");
            return LauncherRenewalOutcome.TransientFailure;
        }

        RenewalResponse? renewed;
        try
        {
            renewed = JsonSerializer.Deserialize<RenewalResponse>(payload, LauncherData.Json);
        }
        catch (JsonException)
        {
            LauncherLog.Write("account", "续期响应无法解析，保留现有登录状态");
            return LauncherRenewalOutcome.TransientFailure;
        }

        if (renewed?.AccessToken is not { Length: > 0 and <= 64 } fresh || !AuthorizationValue.IsMatch(fresh))
        {
            LauncherLog.Write("account", "续期响应无法识别，保留现有登录状态");
            return LauncherRenewalOutcome.TransientFailure;
        }

        cancellation.ThrowIfCancellationRequested();
        DateTimeOffset expiresAt = ResolveExpiry(renewed.ExpiresIn);
        SetToken(fresh, expiresAt);
        LauncherAccountSession.Save(fresh, profile, expiresAt);
        LauncherLog.Write("account",
            $"账号令牌已静默续期，剩余 {(expiresAt - DateTimeOffset.UtcNow).TotalHours:0.#} 小时");
        return LauncherRenewalOutcome.Renewed;
    }

    /// <summary>
    /// 令牌续不上时回到未登录：内存里的令牌清掉，会话文件里**只清令牌**，昵称 / 头像 / 徽章
    /// 原样留着 —— 下一次登录成功会被新的整套资料覆盖，中间不让玩家失去"上次是谁"的线索。
    /// </summary>
    internal static void ForgetToken(LauncherAccount profile, bool writeSession = true, string? reason = null)
    {
        string? previous;
        lock (SessionLock)
        {
            previous = _accessToken;
            SetToken(null, null);
        }
        // 会话文件里本来就没有令牌时不必重写：每次启动都摸一遍 DPAPI 文件没有意义。
        if (writeSession)
            LauncherAccountSession.Save(null, profile, null, reason);
        string message = reason is "rejected" or "expired"
            ? "上次登录令牌已失效，已保留账号资料，请重新授权登录"
            : previous is null
                ? "账号会话里没有令牌，需要重新登录后才能带身份"
                : "账号令牌已失效，已保留资料并回到未登录状态";
        LauncherLog.Write("account", message);
    }
}
