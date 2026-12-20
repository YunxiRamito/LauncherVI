using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    internal string DisplayAccent => Id == "owner-red" ? "#E53935" : Accent;
    internal string? LabelKey => Id switch
    {
        "default" => "styleDefault", "mint" => "styleMint", "sky" => "styleSky", "rose" => "styleRose",
        "lemon" => "styleLemon", "star-scout" => "styleStarScout", "owner-red" => "styleRed",
        "admin-teal" => "styleAdminBlue", "moderator-teal" => "styleModeratorViolet", "hatsune-green" => "styleMiku",
        "gold" => "styleGold", "orange" => "styleOrange", "kotori-red" => "styleKotoriRed",
        "vice-city-pink" => "styleViceCityPink", "tianyi-blue" => "styleTianyiBlue", _ => null
    };

    internal bool IsValid => LabelKey is not null && LauncherPalette.TryParseColor(Accent, out _) &&
        (Id != "vice-city-pink" || Limited && Accent.Equals("#F4A1C0", StringComparison.OrdinalIgnoreCase));
}

internal sealed class LauncherAuthorizationUnavailableException : Exception { }
internal sealed class LauncherCcSignInUnavailableException : Exception { }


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
        "gold" => "styleGold", "orange" => "styleOrange", "kotori-red" => "styleKotoriRed", "vice-city-pink" => "styleViceCityPink",
        "tianyi-blue" => "styleTianyiBlue", _ => "styleUnavailable"
    };
    internal static bool IsTitle(string id) => !string.IsNullOrEmpty(id) &&
        (Title(id) != "accountNoRank" || LauncherRankStyles.Find(id) is not null);

    internal static string RankName(string id, string? language, Func<string, string> text) =>
        LauncherRankStyles.Find(id)?.Label(language) ?? text(Title(id));

    internal static string Title(string id) => id switch
    {
        "owner" => "rankOwner", "admin" => "rankAdmin", "moderator" => "rankModerator", "sponsor" => "rankSponsor",
        "star-scout" => "rankStarScout", "vice-city" => "rankViceCity", "creator" => "rankCreator", _ => "accountNoRank"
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
            ["owner-red"] = "#E53935",
            ["tianyi-blue"] = "#66CCFF",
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
    internal const string DefaultAuthOrigin = "https://console.ramirinko.top";
    internal const string MirrorAuthOrigin = "https://vix.ramirinko.top";
    private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromHours(12);
    // 剩余不到这个时间就静默续期，不打扰玩家。一次续期换一整段新的 12 小时。
    internal static readonly TimeSpan RenewalLeadTime = TimeSpan.FromHours(1);
    internal static TimeSpan RefreshGracePeriod => LauncherAccountSession.RefreshGracePeriod;
    private static string? _accessToken;
    private static DateTimeOffset? _expiresAt;
    private static Uri? _activeAuthOrigin;
    // 令牌与到期时刻要成对读写（续期会同时换掉两者），改动都在这把锁里。
    private static readonly object SessionLock = new();

    internal static IReadOnlyList<Uri> ResolveAuthOrigins()
    {
        Uri primary = LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", DefaultAuthOrigin);
        return LauncherSiteRoutes.OrderedAuthOrigins(primary, Volatile.Read(ref _activeAuthOrigin));
    }

    private static bool IsTransientAuthStatus(HttpStatusCode? status) =>
        status is null || (int)status.Value >= 500 || status.Value == HttpStatusCode.RequestTimeout;

    internal static bool CanEditPreferences => Volatile.Read(ref _accessToken) is not null;

    static LauncherAccountClient()
    {
        LauncherAuth.TokenProvider = static () => CurrentAccessToken;
    }

    /// <summary>宿主内部读当前令牌（绝不暴露给插件、绝不写日志），用于并发 401 去重。</summary>
    internal static string? CurrentAccessToken =>
        LauncherOnlineStatus.AccountsDisabled ? null : Volatile.Read(ref _accessToken);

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

    internal static async Task<LauncherAccount> SignInAsync(LauncherSignInCallback callback, CancellationToken cancellation,
        Action<Uri> authorizationPageReady)
    {
        using var online = new OnlineOperation(OnlineFeature.Account, cancellation);
        var primary = LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", DefaultAuthOrigin);
        IReadOnlyList<Uri> candidates = LauncherSiteRoutes.OrderedAuthOrigins(primary);
        if (candidates.Count == 0) throw new LauncherAuthorizationUnavailableException();
        Uri? origin = null;
        Exception? lastProbeError = null;
        foreach (Uri candidate in candidates)
        {
            try
            {
                if (LauncherOnlineStatus.AccountsDisabled) throw new OperationCanceledException(cancellation);
                await EnsureAuthorizationEndpointAsync(candidate, cancellation).ConfigureAwait(false);
                origin = candidate;
                Volatile.Write(ref _activeAuthOrigin, candidate);
                break;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (error is TimeoutException or HttpRequestException or IOException or SocketException
                or LauncherAuthorizationFailedException or LauncherAuthorizationUnavailableException)
            {
                lastProbeError = error;
            }
        }
        if (origin is null && LauncherSiteRoutes.UsesCcBrowser(candidates[0]))
        {
            cancellation.ThrowIfCancellationRequested();
            online.Complete(false);
            throw new LauncherCcSignInUnavailableException();
        }
        if (origin is null)
            throw lastProbeError ?? new LauncherAuthorizationFailedException();
        cancellation.ThrowIfCancellationRequested();
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(backlog: 4);
        var authority = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var redirectUri = $"http://{authority}{LauncherSignInCallback.CallbackPath}";
        var url = new Uri(origin, $"/launcher/authorize?redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&state={state}&code_challenge={challenge}&lang={Uri.EscapeDataString(callback.Language)}");
        // Bind the loopback listener before the desktop shows the URL or launches the browser.
        authorizationPageReady(url);

        string code;
        try
        {
            code = await callback.WaitForBrowserAsync(listener, authority, state, cancellation).ConfigureAwait(false);
        }
        finally
        {
            listener.Stop();
        }

        if (LauncherOnlineStatus.AccountsDisabled) throw new OperationCanceledException(cancellation);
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
            account.RankTags is not { Length: <= LauncherRankStyles.MaxTags })
            throw new InvalidDataException("Invalid launcher account profile.");
        cancellation.ThrowIfCancellationRequested();
        // 关掉启动器不再等于退出登录：把令牌、到期时刻与资料存下来，下次启动直接续用。
        var signedIn = account.DanmakuStyle is { IsValid: true } ? account : account with { DanmakuStyle = null };
        DateTimeOffset? expiresAt = exchangeResult.AccessToken is null ? null : ResolveExpiry(exchangeResult.ExpiresIn);
        SetToken(exchangeResult.AccessToken, expiresAt);
        LauncherAccountSession.Save(exchangeResult.AccessToken, signedIn, expiresAt);
        MentionSoundSync.Pair(state);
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
        using var online = new OnlineOperation(OnlineFeature.Account, cancellation);
        IReadOnlyList<Uri> candidates = ResolveAuthOrigins();
        if (candidates.Count == 0) throw new OperationCanceledException(cancellation);
        var fallback = new Uri(candidates[0], "/admin/#/account/profile");
        if (!CanEditPreferences)
            return fallback;

        foreach (Uri origin in candidates)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                using var request = AuthorizedRequest(origin, HttpMethod.Post, "/api/launcher/auth/browser-ticket");
                request.Content = JsonContent.Create(new { lang = language });
                byte[] payload = await LauncherData.RequestAsync(request, 1024, timeout.Token).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<BrowserTicketResponse>(payload, LauncherData.Json);
                if (result?.Ticket is { } ticket && LauncherSignInCallback.AuthorizationValue.IsMatch(ticket))
                {
                    Volatile.Write(ref _activeAuthOrigin, origin);
                    // Fixed host and path; only the disposable ticket may cross into the browser (in a fragment, never a query).
                    return new Uri(origin, $"/launcher/personal#ticket={ticket}&lang={Uri.EscapeDataString(language)}");
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (HttpRequestException error) when (!IsTransientAuthStatus(error.StatusCode)) { break; }
            catch (Exception error) when (error is LauncherAuthorizationUnavailableException or HttpRequestException or IOException or InvalidDataException or JsonException) { }
        }
        return fallback;
    }


    internal static async Task<LauncherAccountPreferencesResponse> GetPreferencesAsync(CancellationToken cancellation)
    {
        using var online = new OnlineOperation(OnlineFeature.Account, cancellation);
        Exception? lastError = null;
        foreach (Uri origin in ResolveAuthOrigins())
        {
            try
            {
                using var request = AuthorizedRequest(origin, HttpMethod.Get, "/api/launcher/preferences");
                using var response = await LauncherData.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                if (IsTransientAuthStatus(response.StatusCode))
                {
                    lastError = new HttpRequestException("Upstream error.", null, response.StatusCode);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<LauncherAccountPreferencesResponse>(LauncherData.Json, cancellation).ConfigureAwait(false);
                if (result is null || result.Colors is not { Length: > 0 and <= 32 } ||
                    result.RankTags is not { Length: <= LauncherRankStyles.MaxTags } ||
                    result.Bundles is { Length: > 32 } || result.Preferences is null ||
                    !result.Colors.Contains(result.Preferences.Color, StringComparer.Ordinal))
                    throw new InvalidDataException("Invalid launcher account preferences.");
                Volatile.Write(ref _activeAuthOrigin, origin);
                // Older services omit this field; future bundle IDs should not prevent
                // saving the existing title and color choices on this client.
                return result with { Bundles = result.Bundles?.Where(id => LauncherPreferenceLabels.Bundle(id) is not null)
                    .Distinct(StringComparer.Ordinal).ToArray() };
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (HttpRequestException error) when (!IsTransientAuthStatus(error.StatusCode)) { throw; }
            catch (Exception error) when (error is HttpRequestException or IOException or SocketException or OperationCanceledException)
            {
                lastError = error;
            }
        }
        throw lastError ?? new HttpRequestException("Account service unavailable.");
    }

    internal static async Task<LauncherPreferenceSaveResponse> SavePreferencesAsync(string color, string[]? rankTags, CancellationToken cancellation)
    {
        using var online = new OnlineOperation(OnlineFeature.Account, cancellation);
        Exception? lastError = null;
        foreach (Uri origin in ResolveAuthOrigins())
        {
            try
            {
                using var request = AuthorizedRequest(origin, HttpMethod.Put, "/api/launcher/preferences");
                request.Content = JsonContent.Create(new { color, rankTags });
                using var response = await LauncherData.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                if (IsTransientAuthStatus(response.StatusCode))
                {
                    lastError = new HttpRequestException("Upstream error.", null, response.StatusCode);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<LauncherPreferenceSaveResponse>(LauncherData.Json, cancellation).ConfigureAwait(false);
                if (result?.DanmakuStyle is not { IsValid: true }) throw new InvalidDataException("Invalid saved launcher appearance.");
                Volatile.Write(ref _activeAuthOrigin, origin);
                return result;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (HttpRequestException error) when (!IsTransientAuthStatus(error.StatusCode)) { throw; }
            catch (Exception error) when (error is HttpRequestException or IOException or SocketException or OperationCanceledException)
            {
                lastError = error;
            }
        }
        throw lastError ?? new HttpRequestException("Account service unavailable.");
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
        foreach (Uri origin in ResolveAuthOrigins())
        {
            try
            {
                if (LauncherOnlineStatus.AccountsDisabled) return;
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/launcher/auth/revoke"));
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var response = await LauncherData.Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!IsTransientAuthStatus(response.StatusCode))
                    return;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException or SocketException) { }
        }
    }

    private static HttpRequestMessage AuthorizedRequest(Uri origin, HttpMethod method, string path)
    {
        var token = CurrentAccessToken ?? throw new LauncherAuthorizationUnavailableException();
        var request = new HttpRequestMessage(method, new Uri(origin, path));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task EnsureAuthorizationEndpointAsync(Uri origin, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            if (LauncherSiteRoutes.UsesCcBrowser(origin))
            {
                if (!await LauncherSiteRoutes.CheckCcSignInAsync(LauncherData.Http, timeout.Token).ConfigureAwait(false))
                    throw new LauncherAuthorizationUnavailableException();
                return;
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/launcher/authorize.css"));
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
        if (LauncherOnlineStatus.AccountsDisabled) return false;
        bool secure = uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps;
        bool localDevelopment = uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1";
        if (!secure && !localDevelopment)
            throw new InvalidOperationException("The authorization page must use HTTPS or the configured loopback development host.");

        return await Windows.System.Launcher.LaunchUriAsync(uri);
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
        using var online = new OnlineOperation(OnlineFeature.Account, cancellation);
        if (LauncherOnlineStatus.AccountsDisabled) return LauncherRenewalOutcome.TransientFailure;
        if (Volatile.Read(ref _accessToken) is not { } token)
            return LauncherRenewalOutcome.Rejected;

        byte[]? payload = null;
        foreach (Uri origin in ResolveAuthOrigins())
        {
            if (LauncherOnlineStatus.AccountsDisabled) return LauncherRenewalOutcome.TransientFailure;
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/launcher/auth/refresh"));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                payload = await LauncherData.RequestAsync(request, 8 * 1024, timeout.Token).ConfigureAwait(false);
                Volatile.Write(ref _activeAuthOrigin, origin);
                break;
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
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return LauncherRenewalOutcome.TransientFailure;
            }
            catch (OperationCanceledException)
            {
                LauncherLog.Write("account", $"续期请求超时（{origin.Host}），尝试备用通道或稍后再试");
            }
            catch (Exception error) when (error is HttpRequestException or IOException or SocketException)
            {
                LauncherLog.Write("account", $"续期遇到临时网络异常（{origin.Host}）：{error.GetType().Name} — {error.Message}");
            }
        }
        if (payload is null)
            return LauncherRenewalOutcome.TransientFailure;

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

        if (renewed?.AccessToken is not { Length: > 0 and <= 64 } fresh || !LauncherSignInCallback.AuthorizationValue.IsMatch(fresh))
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
