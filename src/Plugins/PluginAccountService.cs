using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// <see cref="IPluginAccount"/> as the launcher presents it.
///
/// <para>The window owns the account state (<c>MainWindow._account</c>) and pushes a reader
/// in through <see cref="SetSource"/>; this class keeps the last snapshot it announced, so
/// <see cref="Changed"/> fires on real switches only — not on every 设置 repaint that
/// happens to refresh the badge list.</para>
///
/// <para><b>The token never leaves this class.</b> It is read from the current
/// in-memory session and handed to <see cref="AccountAuthHandler"/>, which attaches it per
/// request and only to the launcher's own site origins. <see cref="IPluginAccount"/> has no
/// member that returns it, and nothing here logs it — log lines say "已带账号身份", never a
/// prefix, a length that could be compared against the real one, or the value.</para>
/// </summary>
internal sealed class PluginAccountService : IPluginAccount
{
    private readonly object _gate = new();

    private Func<LauncherAccount?> _source = static () => null;
    private Func<string, CancellationToken, Task<bool>>? _onAuthRejected;
    private LauncherAccount? _profile;
    private LauncherSessionState.Snapshot? _session;
    private string _signature = "<guest>";
    private bool _missingTokenLogged;
    private IReadOnlyList<Uri>? _origins;

    public event EventHandler? Changed;
    internal event EventHandler? PreferencesUpdated;

    /// <summary>Window hands over "where the current account lives"; the first call also publishes.</summary>
    internal void SetSource(Func<LauncherAccount?> source, Func<string, CancellationToken, Task<bool>>? onAuthRejected = null)
    {
        _source = source;
        _onAuthRejected = onAuthRejected;
        Publish();
    }

    public bool SignedIn
    {
        get
        {
            var (profile, token) = Snapshot();
            return profile is not null && token.Length > 0;
        }
    }

    public string DisplayName
    {
        get
        {
            var (profile, token) = Snapshot();
            if (profile is null || token.Length == 0)
                return string.Empty;
            return profile.Nickname.Length > 0 ? profile.Nickname : profile.Username;
        }
    }

    public string AvatarUrl
    {
        get
        {
            var (profile, token) = Snapshot();
            return profile is null || token.Length == 0 ? string.Empty : profile.Avatar;
        }
    }

    public string BadgeId
    {
        get
        {
            var (profile, token) = Snapshot();
            return profile is null || token.Length == 0 ? string.Empty : BadgeOf(profile);
        }
    }

    /// <summary>
    /// Builds a client over the launcher's own request stack (same proxy / cookie / user
    /// agent rules a plugin gets from <see cref="IHttpAccess"/>), with an identity header
    /// added per request. Returns null when the player is not signed in, so a caller can
    /// fall back to <see cref="IHttpAccess.CreateClient"/> without asking twice.
    /// </summary>
    public HttpClient? CreateAuthorizedClient() => CreateClient(null);

    internal HttpClient? CreateClient(LauncherSessionState.Snapshot? bound)
    {
        var (profile, token) = Snapshot();
        if (profile is null || token.Length == 0)
            return null;

        // The transport is rebuilt here rather than borrowed from IHttpAccess: an
        // HttpClient cannot be fed the request its own interface would already have marked
        // as sent, and the identity has to be decided per request, not once per client.
        // Keep this in step with PluginHttpAccess — same scope, same three differences.
        SocketsHttpHandler handler = LauncherConnectionHttp.CreateHandler(
            LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        handler.UseCookies = true;
        handler.CookieContainer = new CookieContainer();
        handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
            DecompressionMethods.Brotli;

        string? Authorize(LauncherSessionState.Snapshot login)
        {
            if (bound != null && !bound.SameLogin(login)) throw new HttpRequestException("Login changed");
            return RequestToken(login);
        }
        var gate = new AccountAuthHandler(handler, Authorize, SiteOrigins(), HandleAuthRejectedAsync,
            () => PreferencesUpdated?.Invoke(this, EventArgs.Empty));
        var client = new HttpClient(OnlineOperation.Guard(gate), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherNet.UserAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return client;
    }

    /// <summary>
    /// Re-read the window's account, compare with what was announced last, and notify the
    /// plugins only when it actually changed. Called from the window's account display
    /// refresh (sign-in finished, sign-out, restored session, rank tags reloaded).
    /// </summary>
    internal void Publish()
    {
        LauncherAccount? profile = LauncherOnlineStatus.AccountsDisabled ? null : _source();
        var session = LauncherAccountClient.CurrentSession;
        bool signedIn = profile is not null && session.Uid == profile.Uid && session.Token is not null;
        if (profile is not null)
        {
            if (!signedIn && !_missingTokenLogged)
            {
                _missingTokenLogged = true;
                LauncherLog.Write("plugins",
                    "账号会话里没有可用令牌：插件按未登录处理（匿名），账号相关请求不会带上身份");
            }
        }
        else
        {
            _missingTokenLogged = false;
        }

        string avatar = profile?.Avatar ?? string.Empty;
        // The signature steers the notification, it is never logged and never leaves here.
        // Avatar goes in by length only: it is a base64 data URI of a few tens of kilobytes,
        // and rebuilding that string on every settings repaint would be wasteful.
        string signature = signedIn
            ? $"{profile!.Uid}|{profile.Username}|{profile.Nickname}|{avatar.Length}|{BadgeOf(profile)}"
            : "<guest>";

        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(signature, _signature, StringComparison.Ordinal)
                || (signedIn && !ReferenceEquals(_session, session));
            if (changed)
            {
                _signature = signature;
                _profile = signedIn ? profile : null;
                _session = signedIn ? session : null;
            }
        }

        if (!changed)
            return;

        LauncherLog.Write("plugins", signedIn
            ? $"账号已就绪：插件可用账号通道（{DisplayNameFor(profile!)}，徽章 {ShowBadge(profile!)}）"
            : "账号未登录：插件按游客身份（匿名）");

        RaiseChanged();
    }

    /// <summary>
    /// Call every subscriber separately: an account switch must reach the healthy plugins
    /// even when one of them throws in its handler.
    /// </summary>
    private void RaiseChanged()
    {
        // Copy the invocation list first, so a handler that subscribes or unsubscribes while
        // it is being called cannot change the list we are iterating.
        if (Changed is not { } handlers)
            return;

        foreach (Delegate listener in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler)listener)(this, EventArgs.Empty);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins",
                    $"账号变化通知失败（订阅方抛错，已忽略，其它插件照常收到）：{error.GetType().Name} — {error.Message}");
            }
        }
    }

    private Delegate[] Snapshot2(out EventHandler? handlers)
    {
        // Copy the invocation list so a handler that subscribes / unsubscribes while being
        // called cannot change the list we are iterating.
        handlers = Changed;
        return handlers?.GetInvocationList() ?? [];
    }

    // MainWindow publishes the renewed identity on its dispatcher. Calling Publish
    // from the networking thread would notify plugins twice or off the UI thread.
    private Task<bool> HandleAuthRejectedAsync(string failedToken, CancellationToken cancellationToken) =>
        _onAuthRejected?.Invoke(failedToken, cancellationToken) ?? Task.FromResult(false);

    private string? RequestToken(LauncherSessionState.Snapshot login)
    {
        lock (_gate)
            return _session?.SameLogin(login) == true ? LauncherAccountClient.AccessTokenFor(login) : null;
    }

    private (LauncherAccount? Profile, string Token) Snapshot()
    {
        lock (_gate)
            return (_profile, _session is null ? string.Empty : LauncherAccountClient.AccessTokenFor(_session) ?? string.Empty);
    }

    private static string BadgeOf(LauncherAccount profile) =>
        profile.RankTags is { Length: > 0 } tags && tags[0].Length > 0 ? tags[0] : string.Empty;

    private static string DisplayNameFor(LauncherAccount profile) =>
        profile.Nickname.Length > 0 ? profile.Nickname : profile.Username;

    private static string ShowBadge(LauncherAccount profile) => BadgeOf(profile) is { Length: > 0 } badge ? badge : "无";

    /// <summary>
    /// Origins the identity may be attached to: the account service and the public site the
    /// launcher itself talks to. Both honour the same developer override as the rest of the
    /// launcher, and only an explicitly ported loopback origin is accepted there.
    /// </summary>
    private IReadOnlyList<Uri> SiteOrigins()
    {
        if (_origins is not null)
            return _origins;

        var origins = new List<Uri>(3);
        Uri authOrigin = LauncherData.ServiceOrigin("LAUNCHER_AUTH_ORIGIN", LauncherAccountClient.DefaultAuthOrigin);
        Uri siteOrigin = LauncherData.ServiceOrigin("LAUNCHER_SITE_ORIGIN", "https://vi.ramirinko.top");
        Add(authOrigin);
        Add(siteOrigin);
        if (string.Equals(authOrigin.Host, "console.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(authOrigin.Host, "console.vi.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(siteOrigin.Host, "vi.ramirinko.top", StringComparison.OrdinalIgnoreCase))
        {
            Add(new Uri(LauncherAccountClient.MirrorAuthOrigin));
            Add(new Uri("https://vi.ramirinko.cc"));
            Add(new Uri($"https://{LauncherConnectionHttp.DirectEdgeIpHost}"));
        }
        _origins = origins;
        return origins;

        void Add(Uri origin)
        {
            if (origins.All(existing => !SameAuthority(existing, origin)))
                origins.Add(origin);
        }
    }

    internal static bool SameAuthority(Uri left, Uri right) =>
        left.Scheme == right.Scheme && left.Host == right.Host && left.Port == right.Port;

    /// <summary>
    /// Adds the identity header to the request it is about to send, and only when the target
    /// is one of <see cref="SiteOrigins"/>. Everything else — a mirror a plugin was pointed
    /// at, an unrelated API — leaves with no identity at all.
    /// </summary>
    private sealed class AccountAuthHandler : DelegatingHandler
    {
        private readonly Func<LauncherSessionState.Snapshot, string?> _token;
        private readonly IReadOnlyList<Uri> _origins;
        private readonly Func<string, CancellationToken, Task<bool>> _onAuthRejected;
        private readonly Action? _onPreferencesUpdated;

        internal AccountAuthHandler(
            HttpMessageHandler inner,
            Func<LauncherSessionState.Snapshot, string?> token,
            IReadOnlyList<Uri> origins,
            Func<string, CancellationToken, Task<bool>> onAuthRejected,
            Action? onPreferencesUpdated = null)
            : base(inner)
        {
            _token = token;
            _origins = origins;
            _onAuthRejected = onAuthRejected;
            _onPreferencesUpdated = onPreferencesUpdated;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var login = LauncherAccountClient.CurrentSession;
            string? sentToken = null;
            if (request.RequestUri is { IsAbsoluteUri: true } target &&
                _origins.Any(origin => SameAuthority(origin, target)) &&
                _token(login) is { Length: > 0 } token)
            {
                sentToken = token;
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (sentToken is null || !login.SameLogin(LauncherAccountClient.CurrentSession))
                return response;
            if (response.IsSuccessStatusCode &&
                request.Method == HttpMethod.Put &&
                request.RequestUri is { AbsolutePath: var path } &&
                path.EndsWith("/api/launcher/preferences", StringComparison.OrdinalIgnoreCase))
            {
                _onPreferencesUpdated?.Invoke();
            }
            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return response;

            bool renewed = await _onAuthRejected(sentToken, cancellationToken).ConfigureAwait(false);
            if (!renewed || request.Method != HttpMethod.Get || request.Content is not null || request.RequestUri is null)
                return response;

            string? freshToken = _token(login);
            if (string.IsNullOrEmpty(freshToken) || string.Equals(freshToken, sentToken, StringComparison.Ordinal))
                return response;

            response.Dispose();
            using var retry = new HttpRequestMessage(HttpMethod.Get, request.RequestUri)
            {
                Version = request.Version,
                VersionPolicy = request.VersionPolicy,
            };
            foreach (var header in request.Headers)
            {
                if (!string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                    retry.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", freshToken);
            return await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);
        }
    }
}
