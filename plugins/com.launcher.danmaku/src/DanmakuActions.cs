using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 弹幕的<b>动作层</b>：点赞 / 发送 / 历史 / @ 补全 / 哦鲸鲸。
///
/// 这里只做「网络 + 命令」，一行渲染代码都没有 —— 画布拿到的是结果对象，爱怎么画怎么画。
/// 五条硬性行为：
/// <list type="number">
/// <item>所有请求都走宿主的 <see cref="IHttpAccess"/>（跟着玩家的代理设置走），不自己 new HttpClient；</item>
/// <item>点赞的 <c>clientId</c> 是 32 位十六进制，生成一次写进插件设置，跨会话不变；</item>
/// <item>点赞本地节流：1000ms 内最多 30 次（站点自己也是这个窗口），超出就排队等，等不到才报「本地节流」；</item>
/// <item>发送默认开启（<c>allowSend=true</c>），关闭后切回纯只读模式，一个请求都不发；
///       发送前只记 host / 长度 / 有没有 @，<b>不记正文</b>；</item>
/// <item>任何网络或解析错误都在这里吃掉、变成结果对象里的一个枚举值，绝不往上抛。</item>
/// </list>
///
/// 失败一律给可分辨的结果（已过期 / 已点过 / 限流 / 被禁言 / nonce 失效 / 游客配额用完），
/// 不是一句「失败」。
/// </summary>
internal sealed class DanmakuActions : IDisposable
{
    /// <summary>哦鲸鲸的固定 uid（站点 <c>_danmaku-inspection.js</c> 写死的 0）。</summary>
    internal const int BotUid = 0;

    /// <summary>设置项：允许发送。默认 true，可关闭以只接收弹幕。</summary>
    internal const string SendSettingKey = "allowSend";

    /// <summary>
    /// 设置项：用启动器账号的身份发言。默认 true —— 登录了就带身份，但玩家可以在
    /// 设置里关掉强制匿名（不想让自己的昵称出现在公开站点上）。
    /// </summary>
    internal const string UseAccountSettingKey = "useAccount";

    /// <summary>设置项：点赞用的客户端标识（32 位十六进制）。</summary>
    internal const string ClientIdSettingKey = "reactionClientId";

    /// <summary>历史接口的硬上限（站点 <c>MAX_ARCHIVE = 50</c>，没有分页参数）。</summary>
    internal const int MaxHistory = 50;

    /// <summary>最近接口的硬上限（站点 <c>MAX_HISTORY = 640</c>）。</summary>
    internal const int MaxRecent = 640;

    private const int LikeWindowMs = 1000;
    private const int LikeWindowLimit = 30;
    private const int LikeMaxWaitMs = 3000;
    private const int MentionQueryLimit = 48;
    private const int MentionCacheEntries = 32;
    private const int MaxTextCodepoints = 60;
    private const int MaxResponseBytes = 512 * 1024;

    /// <summary>流地址坏掉时的兜底（与 <see cref="DanmakuSettings.DefaultStreamUrl"/> 同一个 host）。</summary>
    private const string FallbackBaseUrl = "https://vi.ramirinko.top/api/danmaku";

    private const string DefaultConsoleOrigin = "https://console.ramirinko.top";
    private const string MirrorOrigin = "https://vix.ramirinko.top";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// @ 候选缓存寿命。服务端在场 TTL 只有 45 秒、站点每 20 秒心跳一次，
    /// 缓存必须比它短：8 秒（空查询 5 秒），否则在线 / 离线分组会长期陈旧。
    /// </summary>
    private static readonly TimeSpan MentionCacheLifetime = TimeSpan.FromSeconds(8);

    /// <summary>空查询（只敲了一个 <c>@</c>）的缓存寿命，更短。</summary>
    private static readonly TimeSpan MentionCacheLifetimeEmpty = TimeSpan.FromSeconds(5);

    private readonly IPluginLog _log;
    private readonly IHttpAccess _http;
    internal DanmakuNetwork Network { get; }
    private readonly IPluginSettings _store;
    private readonly Func<string> _streamUrl;
    private readonly IPluginAccount? _account;
    private readonly EventHandler? _accountChanged;

    /// <summary>
    /// 匿名客户端与账号客户端严格隔离：
    /// 匿名 nonce/POST 共用 <see cref="_anonClient"/> 的 Cookie 容器；
    /// 启动器账号接口走 <see cref="_accountClient"/>（宿主自动附带 Bearer 令牌），绝不混用。
    /// </summary>
    private HttpClient? _anonClient;
    private HttpClient? _accountClient;
    private readonly object _gate = new();
    private readonly Queue<long> _likeStamps = new();
    private readonly HashSet<string> _likedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MentionCacheEntry> _mentionCache = new(StringComparer.Ordinal);

    private string? _clientId;
    private int _mentionGeneration;
    private bool _lastUseAccount;
    private bool _accountFallbackLogged;
    private long _launcherDanmakuEndpoint404Until;

    /// <summary>
    /// 管理接口（<c>/api/launcher/danmaku/admin/*</c>）的<b>独立</b> 404/405 标记。
    ///
    /// <para>和发送链路的 <see cref="_launcherDanmakuEndpoint404Until"/> 严格分开：管理接口没上线
    /// 绝不能让普通发送跟着回落到公开通道，反之亦然。</para>
    /// </summary>
    private long _adminEndpointUnavailableUntil;

    private const string AdminUnavailableDetail = "弹幕管理接口尚未在服务端开放（已记录，稍后自动重试）";

    /// <summary><c>GET /api/launcher/danmaku/status</c> 里的 <c>canModerate</c>（owner / admin / moderator）。</summary>
    private volatile bool _canModerate;

    /// <summary>同一响应里的 <c>staff</c>（空串 = 没有管理身份）。</summary>
    private string _staffRole = string.Empty;

    /// <summary>同一响应里的 <c>gold</c>（站长 / 管理的金色身份）。</summary>
    private bool _gold;

    private volatile bool _disposed;

    private bool IsLauncherEndpointMarked404 =>
        Environment.TickCount64 < Volatile.Read(ref _launcherDanmakuEndpoint404Until);

    private bool AdminEndpointUnavailable =>
        Environment.TickCount64 < Volatile.Read(ref _adminEndpointUnavailableUntil);

    private void MarkLauncherEndpoint404() =>
        Volatile.Write(ref _launcherDanmakuEndpoint404Until, Environment.TickCount64 + 300_000);

    /// <summary>管理接口 404/405：十分钟内不再尝试（服务端没部署 / 路由不对）。</summary>
    private void MarkAdminEndpointsUnavailable() =>
        Volatile.Write(ref _adminEndpointUnavailableUntil, Environment.TickCount64 + 600_000);

    private static bool IsEndpointNotDeployed(HttpReply reply) =>
        reply.Status == 404 && string.Equals(ReadString(reply.Body, "error"), "not_found", StringComparison.Ordinal);

    internal DanmakuMuteHub Mutes { get; }

    internal DanmakuActions(IPluginLog log, IHttpAccess http, IPluginSettings store, Func<string> streamUrl,
        DanmakuMuteHub mutes, IPluginAccount? account = null)
    {
        Mutes = mutes;
        _log = log;
        _http = http;
        Network = new DanmakuNetwork(http);
        _store = store;
        _streamUrl = streamUrl;
        _account = account;
        _lastUseAccount = UseAccount;

        // 账号换了（登录 / 退出 / 换人）要能跟着回落或切过去，而不是等下次挂载。
        if (account is not null)
        {
            _accountChanged = (_, _) =>
            {
                // 身份变了，旧客户端的 Cookie 与身份头都不再适用。
                ResetAccountClient();
                // 权限是账号属性：先一刀切关掉，再让上层重新问一次 status（绝不沿用上一个人的能力）。
                ApplyModerationCapability(false, string.Empty, false, "账号变化");
                LogAccountChannel("账号变化");
                AccountChanged?.Invoke(this, EventArgs.Empty);
            };
            account.Changed += _accountChanged;
        }
        LogAccountChannel("账号通道");
    }

    /// <summary>宿主账号切换（登录 / 退出 / 换号）时转发给浮层。</summary>
    internal event EventHandler? AccountChanged;

    /// <summary>用账号身份发言的开关，每次现读设置（关掉 = 强制匿名，即使已登录）。</summary>
    internal bool UseAccount => _store.GetFlag(UseAccountSettingKey, true);

    /// <summary>宿主是否已登录启动器账号。</summary>
    internal bool IsSignedIn => _account?.SignedIn == true;

    /// <summary>当前启动器账号显示名（未登录为空）。</summary>
    internal string AccountDisplayName => _account?.DisplayName ?? string.Empty;

    /// <summary>这一次请求要不要带账号身份：登录了、且玩家没有关掉 <c>useAccount</c>。</summary>
    internal bool AccountChannelActive => UseAccount && _account?.SignedIn == true;

    /// <summary>
    /// 当前账号有没有弹幕管理权限（站点 <c>MODERATOR_ROLES</c> = <c>owner</c> / <c>admin</c> / <c>moderator</c>）。
    ///
    /// <para>真相源只有一个：<c>GET /api/launcher/danmaku/status</c> 的 <c>canModerate</c>。
    /// 登录 / 登出 / 换号时先强制置 <c>false</c> 再重问一次，绝不把上一个人的权限带下去。</para>
    ///
    /// <para>这条和 <see cref="UseAccount"/> 无关：玩家在设置里选「匿名发言」只是发言不带身份，
    /// 不会丢掉自己的管理权限。</para>
    /// </summary>
    internal bool CanModerate => _canModerate;

    /// <summary>站点给的管理角色串（<c>owner</c> / <c>admin</c> / <c>moderator</c>），没有就是空串。</summary>
    internal string StaffRole => _staffRole;

    /// <summary>站长 / 管理的金色身份（站点 <c>status.gold</c>）。</summary>
    internal bool Gold => _gold;

    /// <summary>管理能力变了（拿到 / 丢掉 / 角色换了 / 登出）。UI 与后台订阅都挂在它上面。</summary>
    internal event EventHandler? ModerationCapabilityChanged;

    /// <summary>控制台服务根地址：优先读环境变量 <c>LAUNCHER_AUTH_ORIGIN</c>；若弹幕流已切至 vix 备站则同步走 vix 中继。</summary>
    internal string ConsoleOrigin => ResolveConsoleOrigin(BaseUrl);

    /// <summary>是否走启动器账号弹幕通道（已开启账号通道且目标为官方站点或本地环回测试地址）。</summary>
    internal bool UseLauncherDanmakuChannel => AccountChannelActive && IsOfficialOrLoopback(BaseUrl);

    /// <summary>设置项变更通知：若 <c>useAccount</c> 改变则重置账号客户端并刷新通道日志。</summary>
    internal void OnSettingsChanged()
    {
        ClearMentionCache();
        bool current = UseAccount;
        if (current == _lastUseAccount)
            return;
        _lastUseAccount = current;
        ResetAccountClient();
        LogAccountChannel("设置变化");
    }

    private void ClearMentionCache()
    {
        Interlocked.Increment(ref _mentionGeneration);
        lock (_gate)
            _mentionCache.Clear();
    }

    private void ResetAccountClient()
    {
        lock (_gate)
        {
            // 不立即 Dispose 正在途中的 client，由 GC 兜底回收，避免打断并发请求抛 ObjectDisposedException。
            _accountClient = null;
            _accountFallbackLogged = false;
            _mentionCache.Clear();
        }
        Interlocked.Increment(ref _mentionGeneration);
        Volatile.Write(ref _launcherDanmakuEndpoint404Until, 0);
        Volatile.Write(ref _adminEndpointUnavailableUntil, 0);
    }

    private static void DisposeClientSafe(HttpClient? client)
    {
        if (client is null)
            return;
        try
        {
            client.Dispose();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
        }
    }

    private void LogAccountChannel(string reason)
    {
        if (_account is null)
        {
            _log.Info($"{reason}：宿主没有提供账号能力，弹幕按匿名发送");
            return;
        }
        if (!_account.SignedIn)
        {
            _log.Info($"{reason}：未登录 → 弹幕按匿名发送");
            return;
        }
        if (!UseAccount)
        {
            _log.Info($"{reason}：已登录，但设置里 {UseAccountSettingKey} 关着 → 强制匿名");
            return;
        }
        _log.Info($"{reason}：已登录（{_account.DisplayName}，徽章 {BadgeText()}） → 发送带账号身份");
    }

    private string BadgeText() =>
        _account?.BadgeId is { Length: > 0 } badge ? badge : "无";

    /// <summary>
    /// 点赞用的客户端标识：32 位小写十六进制。第一次用的时候随机生成（加密 RNG）并立刻落盘，
    /// 之后一直读同一个值 —— 变了就等于换了一个人，服务端会当成重复点赞重新计数。
    /// </summary>
    internal string ClientId
    {
        get
        {
            lock (_gate)
            {
                return _clientId ??= LoadOrCreateClientId();
            }
        }
    }

    /// <summary>发送开关。每次现读设置，默认开启（可在菜单中关闭为只读）。</summary>
    internal bool SendEnabled => _store.GetFlag(SendSettingKey, true);

    /// <summary>动作接口的根地址，由弹幕流地址推出来（换镜像就跟着换）。</summary>
    internal string BaseUrl => ResolveBaseUrl(_streamUrl());

    // ---------------------------------------------------------------- 点赞

    /// <summary>
    /// 给一条弹幕点赞。站点对同一个 clientId 是幂等的（重复点返回当前计数），
    /// 所以「已点过」只能靠本地记账区分，这里用 <see cref="_likedIds"/> 记这一次会话点过的 id。
    /// </summary>
    internal async Task<DanmakuLikeResult> LikeAsync(string messageId, CancellationToken cancel = default)
    {
        if (!Guid.TryParseExact(messageId, "D", out _))
            return new DanmakuLikeResult(DanmakuLikeOutcome.Invalid, 0, 0, "弹幕编号不是 UUID");

        bool seen;
        lock (_gate)
            seen = _likedIds.Contains(messageId);

        if (!await WaitForLikeSlotAsync(cancel).ConfigureAwait(false))
            return new DanmakuLikeResult(DanmakuLikeOutcome.ThrottledLocally, 0, 1,
                $"本地节流：{LikeWindowMs}ms 内已点 {LikeWindowLimit} 次");

        string payload = WriteJson(writer =>
        {
            writer.WriteString("id", messageId);
            writer.WriteString("clientId", ClientId);
        });

        HttpReply reply = await CallAsync(HttpMethod.Post, BaseUrl + "/like", payload, cancel)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuLikeResult(DanmakuLikeOutcome.Offline, 0, 0, reply.Failure);

        switch (reply.Status)
        {
            case 200:
            {
                int count = ReadInt(reply.Body, "count", 0);
                lock (_gate)
                {
                    // 只用来区分「这次点上的」和「本机点过的」，别让它无限长。
                    if (_likedIds.Count > 2000)
                        _likedIds.Clear();
                    _likedIds.Add(messageId);
                }
                return seen
                    ? new DanmakuLikeResult(DanmakuLikeOutcome.AlreadyLiked, count, 0, "本机已经点过（服务端幂等）")
                    : new DanmakuLikeResult(DanmakuLikeOutcome.Liked, count, 0, "已点赞");
            }
            case 404:
                return new DanmakuLikeResult(DanmakuLikeOutcome.Expired, 0, 0,
                    ErrorText(reply.Body, "这条弹幕已过期或已下架"));
            case 403:
                return new DanmakuLikeResult(DanmakuLikeOutcome.Blocked, 0, 0,
                    ErrorText(reply.Body, "这条弹幕不能点赞（系统消息）"));
            case 400:
                return new DanmakuLikeResult(DanmakuLikeOutcome.Invalid, 0, 0,
                    ErrorText(reply.Body, "点赞请求格式有误"));
            case 429:
                return new DanmakuLikeResult(DanmakuLikeOutcome.RateLimited, 0,
                    reply.RetryAfterSeconds > 0 ? reply.RetryAfterSeconds : 1,
                    ErrorText(reply.Body, "点赞太快，稍后再试"));
            default:
                return new DanmakuLikeResult(DanmakuLikeOutcome.Unavailable, 0, 0,
                    $"{ErrorText(reply.Body, "点赞暂时不可用")}（HTTP {reply.Status}）");
        }
    }

    /// <summary>
    /// 滑动窗口：窗口内不到 30 次就拿一个名额；满了就等到最早那次滑出去（最多等 3 秒）。
    /// 排队而不是直接失败 —— 连点一串不该表现成"出错"。
    /// </summary>
    private async Task<bool> WaitForLikeSlotAsync(CancellationToken cancel)
    {
        long deadline = Environment.TickCount64 + LikeMaxWaitMs;
        while (true)
        {
            int waitMs;
            lock (_gate)
            {
                long now = Environment.TickCount64;
                while (_likeStamps.Count > 0 && now - _likeStamps.Peek() >= LikeWindowMs)
                    _likeStamps.Dequeue();

                if (_likeStamps.Count < LikeWindowLimit)
                {
                    _likeStamps.Enqueue(now);
                    return true;
                }

                waitMs = (int)Math.Clamp(LikeWindowMs - (now - _likeStamps.Peek()), 1, LikeWindowMs);
            }

            if (Environment.TickCount64 + waitMs > deadline)
                return false;

            try
            {
                await Task.Delay(waitMs, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    // ---------------------------------------------------------------- 发送

    /// <summary>
    /// 发一条弹幕：<c>GET /nonce</c> → <c>POST /api/danmaku</c>。
    ///
    /// <para><b>默认开启</b>：<see cref="SendEnabled"/> 默认为 true；若玩家在插件设置中关闭 <c>allowSend</c>，
    /// 直接返回 <see cref="DanmakuSendOutcome.Disabled"/>，一个字节都不发出去。</para>
    ///
    /// <para>409 <c>stale_request</c> 会重新取 nonce 再试<b>一次</b>（nonce 是一次性的，重放必失败）；
    /// 其它 409（@ 对象不可用 / 引用的弹幕没了）不重试，各自给结果。</para>
    ///
    /// <para>202 表示含链接要人工/模型复核：把 <see cref="DanmakuSendResult.ReviewToken"/> 交给
    /// <see cref="GetReviewAsync"/> 轮询，超时由调用方定。</para>
    /// </summary>
    internal async Task<DanmakuSendResult> SendAsync(
        string text,
        IReadOnlyList<long>? mentions = null,
        string? replyTo = null,
        string? color = null,
        IReadOnlyList<string>? rankTags = null,
        int groupTag = 0,
        bool? sponsorTagFollowColor = null,
        CancellationToken cancel = default,
        bool mentionAll = false)
    {
        if (!SendEnabled)
        {
            _log.Warn($"发送弹幕被拦下：设置里 {SendSettingKey} 已关闭");
            return Failure(DanmakuSendOutcome.Disabled, "发送已关闭（设置 → 插件 → 弹幕 → 允许发送）");
        }

        string body = (text ?? string.Empty).Trim();
        int length = body.EnumerateRunes().Count();
        if (length == 0)
            return Failure(DanmakuSendOutcome.Rejected, "正文为空", "empty_text");
        if (length > MaxTextCodepoints)
            return Failure(DanmakuSendOutcome.Rejected, $"正文最多 {MaxTextCodepoints} 个码位（当前 {length}）", "text_too_long");
        if (replyTo is { Length: > 0 } quote && !Guid.TryParseExact(quote, "D", out _))
            return Failure(DanmakuSendOutcome.Rejected, "引用的弹幕编号不是 UUID", "reply_invalid");

        string baseUrl = BaseUrl;
        string consoleOrigin = ConsoleOrigin;
        bool useLauncherChannel = AccountChannelActive && IsOfficialOrLoopback(baseUrl) && !IsLauncherEndpointMarked404;

        // 只记"发到哪、多长、带没带 @"，正文永远不进日志。
        _log.Info(string.Format(CultureInfo.InvariantCulture,
            "准备发送弹幕：{0} · 长度 {1} 字{2}{3}{4} · 通道={5} · 路由={6}",
            useLauncherChannel ? HostOf(consoleOrigin) : HostOf(baseUrl), length,
            mentions is { Count: > 0 } ? $" · @{mentions.Count} 人" : string.Empty,
            replyTo is { Length: > 0 } ? " · 引用 1 条" : string.Empty,
            groupTag is >= 1 and <= 8 ? $" · {groupTag}群" : string.Empty,
            useLauncherChannel ? "启动器账号" : "公开游客",
            _http.DescribeRoute()));

        bool retried = false;
        bool fellBackFrom404 = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            string nonceUrl = useLauncherChannel ? $"{consoleOrigin}/api/launcher/danmaku/nonce" : $"{baseUrl}/nonce";
            HttpReply nonceReply = await CallAsync(HttpMethod.Get, nonceUrl, null, cancel, useAccount: useLauncherChannel)
                .ConfigureAwait(false);

            // 生产控制台尚未上线 /api/launcher/danmaku/* 时返回 404 {error:"not_found"}：记录日志并无缝回落到公开游客通道。
            if (useLauncherChannel && IsEndpointNotDeployed(nonceReply))
            {
                MarkLauncherEndpoint404();
                useLauncherChannel = false;
                fellBackFrom404 = true;
                _log.Warn($"启动器账号弹幕接口返回 HTTP 404（{nonceUrl}）：无缝回落到公开通道 {baseUrl}");
                nonceReply = await CallAsync(HttpMethod.Get, $"{baseUrl}/nonce", null, cancel, useAccount: false)
                    .ConfigureAwait(false);
            }

            if (!nonceReply.Reached)
                return Failure(DanmakuSendOutcome.Offline, nonceReply.Failure) with { Retried = retried };
            // 站点把 /nonce 也算受保护接口（_danmaku.js:2505-2509）：被禁言时连凭证都取不到，
            // 这里必须报「被禁言」，不能退化成「服务不可用」。
            if (nonceReply.Status == 403 && ReadString(nonceReply.Body, "code") == "muted")
                return MutedResult(nonceReply, "muted") with { Retried = retried };
            if (nonceReply.Status == 401 && useLauncherChannel)
                return Failure(DanmakuSendOutcome.Rejected, "账号登录已过期，请重新登录启动器账号", "auth_expired")
                    with { Retried = retried };
            if (nonceReply.Status != 200)
                return Failure(DanmakuSendOutcome.Unavailable, $"取 nonce 失败：HTTP {nonceReply.Status}", "nonce_failed")
                    with { Retried = retried };

            string nonce = ReadString(nonceReply.Body, "nonce");
            if (!IsLowerHex(nonce, 48))
                return Failure(DanmakuSendOutcome.Unavailable, "nonce 结构不认识（不是 48 位十六进制）", "nonce_invalid")
                    with { Retried = retried };

            string payload = WriteJson(writer =>
            {
                writer.WriteString("text", body);
                writer.WriteString("nonce", nonce);
                if (mentionAll && useLauncherChannel) writer.WriteBoolean("mentionAll", true);
                if (mentions is { Count: > 0 })
                {
                    writer.WriteStartArray("mentions");
                    foreach (long uid in mentions)
                        writer.WriteNumberValue(uid);
                    writer.WriteEndArray();
                }
                if (replyTo is { Length: > 0 })
                    writer.WriteString("replyTo", replyTo);
                if (useLauncherChannel)
                {
                    if (!string.IsNullOrWhiteSpace(color))
                        writer.WriteString("color", color.Trim());
                    if (rankTags is not null)
                    {
                        writer.WriteStartArray("rankTags");
                        foreach (string tag in rankTags)
                            writer.WriteStringValue(tag);
                        writer.WriteEndArray();
                    }
                    if (sponsorTagFollowColor is true)
                        writer.WriteBoolean("sponsorTagFollowColor", true);
                }
                if (groupTag is >= 1 and <= 8)
                    writer.WriteNumber("groupTag", groupTag);
            });

            string postUrl = useLauncherChannel ? $"{consoleOrigin}/api/launcher/danmaku/messages" : baseUrl;
            HttpReply reply = await CallAsync(HttpMethod.Post, postUrl, payload, cancel, useAccount: useLauncherChannel)
                .ConfigureAwait(false);

            if (useLauncherChannel && IsEndpointNotDeployed(reply) && !fellBackFrom404)
            {
                MarkLauncherEndpoint404();
                useLauncherChannel = false;
                fellBackFrom404 = true;
                _log.Warn($"启动器账号发送接口返回 HTTP 404（{postUrl}）：无缝回落到公开通道 {baseUrl}");
                continue;
            }

            if (!reply.Reached)
                return Failure(DanmakuSendOutcome.Offline, reply.Failure) with { Retried = retried };

            if (reply.Status == 409 && ReadString(reply.Body, "code") == "stale_request" && !retried)
            {
                retried = true;
                _log.Info("发送被判定为 stale_request：重新取 nonce 再试一次");
                continue;
            }

            return InterpretSend(reply, useLauncherChannel) with
            {
                Retried = retried,
                UsedLauncherChannel = useLauncherChannel,
                CooldownSeconds = reply.CooldownSeconds,
            };
        }

        return Failure(DanmakuSendOutcome.StaleRequest, "nonce 连续失效（重试一次仍然失败）", "stale_request")
            with { Retried = true };
    }

    /// <summary>
    /// 问哦鲸鲸：就是带 <c>mentions:[0]</c> 的发送（站点也接受正文里手打 <c>@哦鲸鲸</c>）。
    /// 回复不占这条消息，而是另来一条 <c>kind:"ai"</c> 的弹幕，用 <see cref="DanmakuMessage.IsAiReply"/> 认。
    /// 游客每天只有 1 次：配额用完返回 <see cref="DanmakuSendOutcome.GuestBotUsed"/>。
    /// </summary>
    internal Task<DanmakuSendResult> AskBotAsync(string question, string? replyTo = null,
        CancellationToken cancel = default) =>
        SendAsync(question, [BotUid], replyTo, cancel: cancel);

    /// <summary>轮询链接复核（<c>POST /api/launcher/danmaku/review</c> 或 <c>/api/danmaku/review</c>）。202 之后调它。</summary>
    internal async Task<DanmakuReviewResult> GetReviewAsync(string reviewToken, bool useLauncherChannel = false,
        CancellationToken cancel = default)
    {
        if (!IsLowerHex(reviewToken, 48))
            return new DanmakuReviewResult(false, string.Empty, null, "token_invalid", 0,
                "复核编号不是 48 位十六进制");

        string payload = WriteJson(writer => writer.WriteString("token", reviewToken));
        bool launcher = useLauncherChannel && AccountChannelActive && !IsLauncherEndpointMarked404;
        string url = launcher ? $"{ConsoleOrigin}/api/launcher/danmaku/review" : $"{BaseUrl}/review";
        HttpReply reply = await CallAsync(HttpMethod.Post, url, payload, cancel, useAccount: launcher)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuReviewResult(false, string.Empty, null, string.Empty, 0, reply.Failure);
        if (reply.Status == 404)
            return new DanmakuReviewResult(false, "rejected", null, "review_not_found", 0,
                ErrorText(reply.Body, "链接审核已过期或不存在"));
        if (reply.Status != 200)
            return new DanmakuReviewResult(false, string.Empty, null, string.Empty, 0, $"HTTP {reply.Status}");

        string state = ReadString(reply.Body, "state");
        string code = ReadString(reply.Body, "code");
        int retryAfter = ReadInt(reply.Body, "retryAfter", 0);
        DanmakuMessage? message = TryReadMessage(reply.Body, "message");
        string detail = ErrorText(reply.Body, string.Empty);
        return new DanmakuReviewResult(state.Length > 0, state, message, code, retryAfter, detail);
    }

    // ---------------------------------------------------------------- 启动器账号外观 / 禁言 / 在线态

    /// <summary>读取账号已解锁的配色、徽章与当前偏好（<c>GET /api/launcher/preferences</c>）。</summary>
    internal async Task<DanmakuPreferencesResult> GetPreferencesAsync(CancellationToken cancel = default)
    {
        if (!IsSignedIn)
            return new DanmakuPreferencesResult(false, [], [], [], "default", null, "尚未登录启动器账号");

        HttpReply reply = await CallAsync(HttpMethod.Get, $"{ConsoleOrigin}/api/launcher/preferences", null, cancel,
            useAccount: true).ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuPreferencesResult(false, [], [], [], "default", null, reply.Failure);
        if (reply.Status != 200)
            return new DanmakuPreferencesResult(false, [], [], [], "default", null,
                $"{ErrorText(reply.Body, "读取外观偏好失败")}（HTTP {reply.Status}）");

        try
        {
            using JsonDocument doc = JsonDocument.Parse(reply.Body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new DanmakuPreferencesResult(false, [], [], [], "default", null, "偏好响应格式异常");

            IReadOnlyList<string> colors = ReadStringArray(root, "colors");
            IReadOnlyList<string> rankTags = ReadStringArray(root, "rankTags");
            IReadOnlyList<string> bundles = ReadStringArray(root, "bundles");

            string selectedColor = "default";
            IReadOnlyList<string>? selectedRankTags = null;
            if (root.TryGetProperty("preferences", out JsonElement prefs) && prefs.ValueKind == JsonValueKind.Object)
            {
                string c = ReadString(prefs, "color");
                if (c.Length > 0)
                    selectedColor = c;
                if (prefs.TryGetProperty("rankTags", out JsonElement rt) && rt.ValueKind == JsonValueKind.Array)
                    selectedRankTags = ReadStringArray(prefs, "rankTags");
            }

            return new DanmakuPreferencesResult(true, colors, rankTags, bundles, selectedColor, selectedRankTags,
                string.Empty);
        }
        catch (JsonException)
        {
            return new DanmakuPreferencesResult(false, [], [], [], "default", null, "偏好 JSON 解析失败");
        }
    }

    /// <summary>
    /// 保存账号弹幕配色与装备徽章（<c>PUT /api/launcher/preferences</c>）。
    ///
    /// <para>返回的不只是"成没成"：<see cref="DanmakuPreferencesSaveResult.Reached"/> 区分"压根没连上"和
    /// "服务器回了错"，<see cref="DanmakuPreferencesSaveResult.Retryable"/> 说这一笔值不值得排队重发。
    /// 调用方（<see cref="DanmakuPreferenceHub"/>）据此决定写穿缓存、排队补发还是让面板回滚。</para>
    /// </summary>
    internal async Task<DanmakuPreferencesSaveResult> SavePreferencesAsync(string color,
        IReadOnlyList<string>? rankTags, CancellationToken cancel = default)
    {
        if (!IsSignedIn)
            return new DanmakuPreferencesSaveResult(false, DanmakuLocale.PreferenceSignInRequired(null));

        string payload = WriteJson(writer =>
        {
            writer.WriteString("color", string.IsNullOrWhiteSpace(color) ? "default" : color.Trim());
            if (rankTags is null)
            {
                writer.WriteNull("rankTags");
            }
            else
            {
                writer.WriteStartArray("rankTags");
                foreach (string tag in rankTags)
                    writer.WriteStringValue(tag);
                writer.WriteEndArray();
            }
        });

        HttpReply reply = await CallAsync(HttpMethod.Put, $"{ConsoleOrigin}/api/launcher/preferences", payload, cancel,
            useAccount: true).ConfigureAwait(false);
        if (!reply.Reached)
        {
            // 超时 / 代理断 / DNS：一个字节都没送到服务器，排队重发有意义（取消除外）。
            return new DanmakuPreferencesSaveResult(false, reply.Failure)
            {
                Reached = false,
                Retryable = !cancel.IsCancellationRequested,
            };
        }

        if (reply.Status is >= 200 and < 300)
        {
            // 以服务器回执里的值为准（站点可能把颜色归一成别的 id），别把本地猜的那份写进缓存。
            (string savedColor, IReadOnlyList<string>? savedTags) = ReadSavedPreferences(reply.Body);
            return new DanmakuPreferencesSaveResult(true, "已保存")
            {
                Reached = true,
                Status = reply.Status,
                SavedColor = savedColor,
                SavedRankTags = savedTags,
            };
        }

        if (reply.Status == 401)
        {
            return new DanmakuPreferencesSaveResult(false,
                ErrorText(reply.Body, "账号登录已过期，请重新登录启动器账号"))
            {
                Reached = true,
                Status = reply.Status,
                Retryable = false,
            };
        }

        return new DanmakuPreferencesSaveResult(false,
            $"{ErrorText(reply.Body, "保存外观偏好失败")}（HTTP {reply.Status}）")
        {
            Reached = true,
            Status = reply.Status,
            // 429 / 5xx 是"等等再来"，重发有意义；400 / 403 是"这个选择不行"，重发只会再被拒一次。
            Retryable = reply.Status is 408 or 429 or >= 500,
        };
    }

    /// <summary>从 <c>PUT /api/launcher/preferences</c> 回执里读服务器确认过的 <c>preferences.color</c> / <c>rankTags</c>。</summary>
    private static (string Color, IReadOnlyList<string>? RankTags) ReadSavedPreferences(string json)
    {
        if (!TryReadProperty(json, "preferences", out JsonElement prefs) || prefs.ValueKind != JsonValueKind.Object)
            return (string.Empty, null);

        string color = ReadString(prefs, "color");
        if (!prefs.TryGetProperty("rankTags", out JsonElement tags) || tags.ValueKind != JsonValueKind.Array)
            return (color, null);
        return (color, ReadStringArray(prefs, "rankTags"));
    }

    /// <summary>
    /// 读一次 <c>GET /api/launcher/danmaku/status</c>：同时拿到「我还能不能发言」和「我有没有管理权限」。
    ///
    /// <para><b>必须优先用 <see cref="IPluginAccount.CreateAuthorizedClient"/>：</b>服务端就是靠这个
    /// Bearer 认人的（<c>launcherAuth.account(req)</c>），走匿名客户端永远只能得到
    /// <c>canModerate:false</c>。未登录时一个请求都不发，能力直接判 false。</para>
    ///
    /// <para>这条通道和 <see cref="UseLauncherDanmakuChannel"/> 无关：匿名发言的玩家照样要能管理。</para>
    /// </summary>
    internal async Task<DanmakuMuteState?> RefreshStatusAsync(CancellationToken cancel = default)
    {
        if (_account is null || !_account.SignedIn)
        {
            ApplyModerationCapability(false, string.Empty, false, "未登录");
            return null;
        }

        if (IsLauncherEndpointMarked404)
        {
            ApplyModerationCapability(false, string.Empty, false, "启动器弹幕接口未部署");
            return null;
        }

        HttpReply reply = await CallAsync(HttpMethod.Get, $"{ConsoleOrigin}/api/launcher/danmaku/status", null, cancel,
            useAccount: true).ConfigureAwait(false);

        if (IsEndpointNotDeployed(reply))
        {
            MarkLauncherEndpoint404();
            ApplyModerationCapability(false, string.Empty, false, "启动器弹幕接口未部署（404）");
            _log.Info("启动器账号弹幕状态接口返回 404（服务端未部署），跳过账号禁言预检");
            return null;
        }
        if (!reply.Reached)
        {
            // 网络抖动不改变已知权限：保持现状，等下一次心跳再对账。
            return null;
        }
        if (reply.Status == 401)
        {
            ApplyModerationCapability(false, string.Empty, false, "登录已过期（401）");
            return null;
        }
        if (reply.Status == 403)
        {
            ApplyModerationCapability(false, string.Empty, false, "无管理权限（403）");
            return null;
        }
        if (reply.Status != 200)
        {
            // 429 / 5xx / 其它：这是<b>瞬时</b>故障，不是降权信号。和上面的网络抖动同样处理 ——
            // 保持已知权限，等下一次心跳再对账（否则一次 502 就会把「管」入口、SSE 和复核队列全清掉）。
            _log.Info($"状态接口暂时不可用（HTTP {reply.Status}）：保持当前管理权限，等下次心跳对账");
            return null;
        }

        ApplyModerationCapability(
            ReadBool(reply.Body, "canModerate", false),
            ReadString(reply.Body, "staff"),
            ReadBool(reply.Body, "gold", false),
            "status");

        if (!DanmakuMuteState.TryParse(reply.Body, out DanmakuMuteState state))
            return null;

        Mutes.Publish(state);
        return state;
    }

    /// <summary>兼容旧调用点：拿到禁言状态，顺带把管理能力对齐（同一个请求，不重复发）。</summary>
    internal Task<DanmakuMuteState?> GetAccountMuteStatusAsync(CancellationToken cancel = default) =>
        RefreshStatusAsync(cancel);

    /// <summary>写入管理能力；真的变了才广播 <see cref="ModerationCapabilityChanged"/>。</summary>
    private void ApplyModerationCapability(bool canModerate, string staff, bool gold, string reason)
    {
        string nextStaff = (staff ?? string.Empty).Trim();
        bool changed = _canModerate != canModerate ||
                       !string.Equals(_staffRole, nextStaff, StringComparison.Ordinal) ||
                       _gold != gold;
        _canModerate = canModerate;
        _staffRole = nextStaff;
        _gold = gold;
        if (!changed)
            return;
        _log.Info(canModerate
            ? $"弹幕管理权限：已开启（角色 {nextStaff}{(_gold ? " · 金色" : string.Empty)}，来源 {reason}）"
            : $"弹幕管理权限：已关闭（来源 {reason}）");
        try
        {
            ModerationCapabilityChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
        }
    }

    /// <summary>
    /// 权限被撤销（实时订阅收到 401/403、或上层确认降权）：立刻关能力并广播，让 UI 与后台连接同一帧停下。
    /// </summary>
    internal void InvalidateModeration(string reason) =>
        ApplyModerationCapability(false, string.Empty, false, reason);

    /// <summary>
    /// 玩家手动打开 / 刷新管理面板时清掉「接口未开放」标记：万一是服务端刚部署上去的，
    /// 不该让他白等十分钟。只由用户动作触发，后台轮询不会调它。
    /// </summary>
    internal void ClearAdminEndpointMarker() =>
        Volatile.Write(ref _adminEndpointUnavailableUntil, 0);

    /// <summary>上报启动器弹幕在线心跳（<c>POST /api/launcher/danmaku/presence</c>）；返回实时区开关（未知为 null）。</summary>
    internal async Task<bool?> SendPresenceAsync(CancellationToken cancel = default)
    {
        if (!UseLauncherDanmakuChannel || IsLauncherEndpointMarked404)
            return null;

        HttpReply reply = await CallAsync(HttpMethod.Post, $"{ConsoleOrigin}/api/launcher/danmaku/presence", "{}",
            cancel, useAccount: true).ConfigureAwait(false);
        if (IsEndpointNotDeployed(reply))
        {
            MarkLauncherEndpoint404();
            _log.Info("启动器账号弹幕在线心跳接口返回 404（服务端未部署），暂停心跳");
            return null;
        }
        if (!reply.Reached || reply.Status != 200)
            return null;

        if (TryReadProperty(reply.Body, "active", out JsonElement activeEl) &&
            activeEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return activeEl.GetBoolean();
        return null;
    }

    // ================================================================ 管理员动作（WP3）
    //
    // 全部走 /api/launcher/danmaku/admin/*：Bearer 鉴权 + 一次性 nonce + 服务端角色校验。
    // 这一组的失败**绝不**影响普通发送链路：独立的 _adminEndpointUnavailableUntil 标记，
    // 服务端没部署就十分钟内不再问，发送照常。

    /// <summary>管理接口根地址（和弹幕接口同一个控制台源）。</summary>
    private string AdminUrl(string suffix) => $"{ConsoleOrigin}/api/launcher/danmaku/admin/{suffix}";

    /// <summary>写操作前的统一闸门：没权限 / 接口没部署都在这里挡下，一个请求都不发。</summary>
    private bool TryBlockAdmin(out DanmakuAdminOutcome outcome, out string detail)
    {
        if (AdminEndpointUnavailable)
        {
            outcome = DanmakuAdminOutcome.NotDeployed;
            detail = AdminUnavailableDetail;
            return true;
        }
        if (!IsSignedIn)
        {
            outcome = DanmakuAdminOutcome.NotPermitted;
            detail = "尚未登录启动器账号";
            return true;
        }
        if (!CanModerate)
        {
            outcome = DanmakuAdminOutcome.NotPermitted;
            detail = "当前账号没有弹幕管理权限";
            return true;
        }
        outcome = DanmakuAdminOutcome.Ok;
        detail = string.Empty;
        return false;
    }

    /// <summary>管理接口的状态码 → 结果分类 + 给玩家看的一句话（403 / 402 必须说清是权限问题）。</summary>
    private DanmakuAdminOutcome ReadAdminStatus(HttpReply reply, out string detail)
    {
        string code = ReadString(reply.Body, "code");
        string error = ErrorText(reply.Body, string.Empty);
        switch (reply.Status)
        {
            case 200 or 201:
                detail = string.Empty;
                return DanmakuAdminOutcome.Ok;
            case 400:
                detail = error.Length > 0 ? error : "管理请求无效";
                return DanmakuAdminOutcome.Rejected;
            case 401:
                detail = "账号登录已过期，请重新登录启动器账号";
                return DanmakuAdminOutcome.Unauthorized;
            case 402:
                detail = error.Length > 0 ? error : "账号权限不足（HTTP 402），请确认这个账号已开通弹幕管理";
                return DanmakuAdminOutcome.NotPermitted;
            case 403:
                detail = error.Length > 0 ? error : "当前账号无弹幕管理权限。";
                return DanmakuAdminOutcome.NotPermitted;
            case 404:
                // 只有「整条路由不存在」（服务端回 {error:"not_found"}）才算接口没部署；
                // 单条记录不存在（例如解禁一条已经结束的禁言）是业务 404，绝不能因此把整个管理接口停掉。
                if (IsEndpointNotDeployed(reply))
                {
                    MarkAdminEndpointsUnavailable();
                    detail = AdminUnavailableDetail;
                    return DanmakuAdminOutcome.NotDeployed;
                }
                detail = error.Length > 0 ? error : "这条记录已不存在";
                return DanmakuAdminOutcome.NotFound;
            case 405:
                MarkAdminEndpointsUnavailable();
                detail = "管理接口不接受这个请求方法（HTTP 405）";
                return DanmakuAdminOutcome.NotDeployed;
            case 409:
                detail = error.Length > 0 ? error : "这条记录已被其他操作处理";
                return string.Equals(code, "stale_request", StringComparison.Ordinal)
                    ? DanmakuAdminOutcome.StaleRequest
                    : DanmakuAdminOutcome.Conflict;
            case 415:
                detail = error.Length > 0 ? error : "管理请求的 Content-Type 不被接受";
                return DanmakuAdminOutcome.Rejected;
            case 429:
                detail = error.Length > 0 ? error : "管理操作太频繁，稍后再试";
                return DanmakuAdminOutcome.RateLimited;
            default:
                detail = error.Length > 0 ? $"{error}（HTTP {reply.Status}）" : $"弹幕管理暂时不可用（HTTP {reply.Status}）";
                return DanmakuAdminOutcome.Unavailable;
        }
    }

    /// <summary>
    /// 取一次性 nonce：<c>GET /api/launcher/danmaku/admin/nonce?action=mute|review</c>。
    /// 写操作（禁言 / 复核）必须先拿它，服务端会把 nonce 绑到 <c>launcher-admin:动作:账号</c>。
    /// </summary>
    internal async Task<DanmakuAdminNonceResult> GetAdminNonceAsync(string action, CancellationToken cancel = default)
    {
        string wanted = (action ?? string.Empty).Trim();
        if (wanted is not ("mute" or "review"))
            return new DanmakuAdminNonceResult(false, string.Empty, "管理操作只能是 mute 或 review", DanmakuAdminOutcome.Rejected);
        if (TryBlockAdmin(out DanmakuAdminOutcome blocked, out string blockedDetail))
            return new DanmakuAdminNonceResult(false, string.Empty, blockedDetail, blocked);

        HttpReply reply = await CallAsync(HttpMethod.Get, $"{AdminUrl("nonce")}?action={wanted}", null, cancel,
            useAccount: true).ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuAdminNonceResult(false, string.Empty, reply.Failure, DanmakuAdminOutcome.Offline);

        DanmakuAdminOutcome outcome = ReadAdminStatus(reply, out string detail);
        if (outcome != DanmakuAdminOutcome.Ok)
            return new DanmakuAdminNonceResult(false, string.Empty, detail, outcome);

        string nonce = ReadString(reply.Body, "nonce");
        if (nonce.Length is < 8 or > 128)
            return new DanmakuAdminNonceResult(false, string.Empty, "服务端给的 nonce 结构不认识", DanmakuAdminOutcome.Unavailable);
        return new DanmakuAdminNonceResult(true, nonce, string.Empty, DanmakuAdminOutcome.Ok);
    }

    /// <summary>
    /// 封禁一条弹幕并对发送者禁言：<c>action=mute</c> nonce → <c>POST /api/launcher/danmaku/admin/mutes</c>。
    ///
    /// <para>时长用站点自己的令牌：<c>10m</c> / <c>30m</c> / <c>24h</c> / <c>3d</c> / <c>7d</c> / <c>30d</c> /
    /// <c>180d</c> / <c>permanent</c>，自定义 <c>{1-4320}h</c> 与 <c>{1-180}d</c>。</para>
    /// </summary>
    internal async Task<DanmakuMuteActionResult> MuteMessageAsync(string messageId, string duration,
        CancellationToken cancel = default)
    {
        if (!Guid.TryParseExact(messageId, "D", out _))
            return new DanmakuMuteActionResult(false, null, "弹幕编号不是 UUID", DanmakuAdminOutcome.Rejected);
        string span = (duration ?? string.Empty).Trim();
        if (!DanmakuMuteDuration.IsValidToken(span))
            return new DanmakuMuteActionResult(false, null, "禁言时长无效", DanmakuAdminOutcome.Rejected);

        // stale_request（nonce 被别处消费 / 过期）重试一次就够了，再失败就是真的不对。
        for (int attempt = 0; attempt < 2; attempt++)
        {
            DanmakuAdminNonceResult nonce = await GetAdminNonceAsync("mute", cancel).ConfigureAwait(false);
            if (!nonce.Ok)
                return new DanmakuMuteActionResult(false, null, nonce.Detail, nonce.Outcome);

            string payload = WriteJson(writer =>
            {
                writer.WriteString("nonce", nonce.Nonce);
                writer.WriteString("messageId", messageId);
                writer.WriteString("duration", span);
            });

            HttpReply reply = await CallAsync(HttpMethod.Post, AdminUrl("mutes"), payload, cancel, useAccount: true)
                .ConfigureAwait(false);
            if (!reply.Reached)
                return new DanmakuMuteActionResult(false, null, reply.Failure, DanmakuAdminOutcome.Offline);

            DanmakuAdminOutcome outcome = ReadAdminStatus(reply, out string detail);
            if (outcome == DanmakuAdminOutcome.StaleRequest && attempt == 0)
                continue;
            if (outcome != DanmakuAdminOutcome.Ok)
                return new DanmakuMuteActionResult(false, null, detail, outcome);

            DanmakuMuteRecord? mute = TryReadMute(reply.Body, "mute");
            _log.Info($"管理禁言成功：{messageId} · {span}");
            return new DanmakuMuteActionResult(true, mute, "已封禁这条弹幕并对发送者禁言", DanmakuAdminOutcome.Ok);
        }

        return new DanmakuMuteActionResult(false, null, "管理请求已失效，请重试一次", DanmakuAdminOutcome.StaleRequest);
    }

    /// <summary>生效中的禁言列表：<c>GET /api/launcher/danmaku/admin/mutes</c>。</summary>
    internal async Task<DanmakuMutesResult> ListMutesAsync(CancellationToken cancel = default)
    {
        if (TryBlockAdmin(out DanmakuAdminOutcome blocked, out string blockedDetail))
            return new DanmakuMutesResult(false, [], blockedDetail, blocked);

        HttpReply reply = await CallAsync(HttpMethod.Get, AdminUrl("mutes"), null, cancel, useAccount: true)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuMutesResult(false, [], reply.Failure, DanmakuAdminOutcome.Offline);

        DanmakuAdminOutcome outcome = ReadAdminStatus(reply, out string detail);
        if (outcome != DanmakuAdminOutcome.Ok)
            return new DanmakuMutesResult(false, [], detail, outcome);

        var list = new List<DanmakuMuteRecord>();
        if (TryReadProperty(reply.Body, "mutes", out JsonElement mutes) && mutes.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in mutes.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;
                if (DanmakuMuteRecord.TryParse(entry, out DanmakuMuteRecord? record) && record is not null)
                    list.Add(record);
            }
        }
        return new DanmakuMutesResult(true, list, string.Empty, DanmakuAdminOutcome.Ok);
    }

    /// <summary>解除一条禁言：<c>DELETE /api/launcher/danmaku/admin/mutes/{id}</c>。</summary>
    internal async Task<DanmakuLiftMuteResult> LiftMuteAsync(string muteId, CancellationToken cancel = default)
    {
        string raw = (muteId ?? string.Empty).Trim();
        if (!Guid.TryParseExact(raw, "D", out _))
            return new DanmakuLiftMuteResult(false, "禁言编号不是 UUID", DanmakuAdminOutcome.Rejected);
        // 服务端路由只认小写 UUID（^admin\/mutes\/[a-f0-9-]{36}$），归一后再拼路径。
        string id = raw.ToLowerInvariant();
        if (TryBlockAdmin(out DanmakuAdminOutcome blocked, out string blockedDetail))
            return new DanmakuLiftMuteResult(false, blockedDetail, blocked);

        HttpReply reply = await CallAsync(HttpMethod.Delete, AdminUrl($"mutes/{id}"), null, cancel, useAccount: true)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuLiftMuteResult(false, reply.Failure, DanmakuAdminOutcome.Offline);

        DanmakuAdminOutcome outcome = ReadAdminStatus(reply, out string detail);
        if (outcome == DanmakuAdminOutcome.NotFound)
            detail = "这条禁言已经结束了";
        _log.Info(outcome == DanmakuAdminOutcome.Ok ? $"已解除禁言 {id}" : $"解除禁言失败：{detail}");
        return new DanmakuLiftMuteResult(outcome == DanmakuAdminOutcome.Ok, detail, outcome);
    }

    /// <summary>
    /// 人工复核队列：<c>GET /api/launcher/danmaku/admin/word-review?status=&amp;limit=&amp;cursor=</c>。
    /// <paramref name="status"/> ∈ <c>pending</c> / <c>released</c> / <c>banned</c> / <c>all</c>，游标原样回传。
    /// </summary>
    internal async Task<DanmakuWordReviewPage> ListWordReviewsAsync(string status = "pending", int limit = 50,
        string? cursor = null, CancellationToken cancel = default)
    {
        string filter = (status ?? "pending").Trim();
        if (filter is not ("pending" or "released" or "banned" or "all"))
            return new DanmakuWordReviewPage(false, [], string.Empty, false, "复核状态无效", DanmakuAdminOutcome.Rejected);
        int take = Math.Clamp(limit, 1, 100);
        if (TryBlockAdmin(out DanmakuAdminOutcome blocked, out string blockedDetail))
            return new DanmakuWordReviewPage(false, [], string.Empty, false, blockedDetail, blocked);

        var query = new StringBuilder();
        query.Append("?status=").Append(filter).Append("&limit=").Append(take.ToString(CultureInfo.InvariantCulture));
        if (cursor is { Length: > 0 } pointer && pointer.Length <= 128)
            query.Append("&cursor=").Append(Uri.EscapeDataString(pointer));

        HttpReply reply = await CallAsync(HttpMethod.Get, AdminUrl("word-review") + query, null, cancel,
            useAccount: true).ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuWordReviewPage(false, [], string.Empty, false, reply.Failure, DanmakuAdminOutcome.Offline);

        DanmakuAdminOutcome outcome = ReadAdminStatus(reply, out string detail);
        if (outcome != DanmakuAdminOutcome.Ok)
            return new DanmakuWordReviewPage(false, [], string.Empty, false, detail, outcome);

        var records = new List<DanmakuWordReview>();
        if (TryReadProperty(reply.Body, "records", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in array.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;
                if (DanmakuWordReview.TryParse(entry, out DanmakuWordReview? record) && record is not null)
                    records.Add(record);
            }
        }
        string next = ReadString(reply.Body, "nextCursor");
        bool hasMore = reply.Body.Length > 0 && TryReadProperty(reply.Body, "hasMore", out JsonElement more) &&
                       more.ValueKind == JsonValueKind.True;
        return new DanmakuWordReviewPage(true, records, next, hasMore, string.Empty, DanmakuAdminOutcome.Ok);
    }

    /// <summary>
    /// 决断一条待复核：<c>action=review</c> nonce → <c>POST /api/launcher/danmaku/admin/word-review</c>。
    /// <paramref name="action"/> 是 <c>release</c> 或 <c>ban</c>；<paramref name="duration"/> 只在 <c>ban</c> 时需要。
    /// </summary>
    internal async Task<DanmakuWordDecisionResult> DecideWordReviewAsync(string messageId, string action,
        string? duration, CancellationToken cancel = default)
    {
        if (!Guid.TryParseExact(messageId, "D", out _))
            return new DanmakuWordDecisionResult(false, string.Empty, false, false, null, string.Empty, string.Empty,
                "弹幕编号不是 UUID", DanmakuAdminOutcome.Rejected);
        string verb = (action ?? string.Empty).Trim();
        if (verb is not ("release" or "ban"))
            return new DanmakuWordDecisionResult(false, string.Empty, false, false, null, string.Empty, string.Empty,
                "复核动作只能是 release 或 ban", DanmakuAdminOutcome.Rejected);
        string span = verb == "ban" ? (duration ?? string.Empty).Trim() : string.Empty;
        if (verb == "ban" && !DanmakuMuteDuration.IsValidToken(span))
            return new DanmakuWordDecisionResult(false, string.Empty, false, false, null, string.Empty, string.Empty,
                "封禁时长无效", DanmakuAdminOutcome.Rejected);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            DanmakuAdminNonceResult nonce = await GetAdminNonceAsync("review", cancel).ConfigureAwait(false);
            if (!nonce.Ok)
                return new DanmakuWordDecisionResult(false, string.Empty, false, false, null, string.Empty, string.Empty,
                    nonce.Detail, nonce.Outcome);

            string payload = WriteJson(writer =>
            {
                writer.WriteString("nonce", nonce.Nonce);
                writer.WriteString("messageId", messageId);
                writer.WriteString("action", verb);
                if (span.Length > 0)
                    writer.WriteString("duration", span);
            });

            HttpReply reply = await CallAsync(HttpMethod.Post, AdminUrl("word-review"), payload, cancel,
                useAccount: true).ConfigureAwait(false);
            if (!reply.Reached)
                return new DanmakuWordDecisionResult(false, string.Empty, false, false, null, string.Empty, string.Empty,
                    reply.Failure, DanmakuAdminOutcome.Offline);

            DanmakuAdminOutcome outcome = ReadAdminStatus(reply, out string detail);
            if (outcome == DanmakuAdminOutcome.StaleRequest && attempt == 0)
                continue;
            if (outcome != DanmakuAdminOutcome.Ok)
                return new DanmakuWordDecisionResult(false, string.Empty, false, false, null, string.Empty, string.Empty,
                    detail, outcome);

            bool muted = ReadBool(reply.Body, "muted", false);
            string status = ReadString(reply.Body, "status");
            bool permanent = false;
            DateTimeOffset? expiresAt = null;
            if (TryReadProperty(reply.Body, "expiresAt", out JsonElement until))
            {
                if (until.ValueKind == JsonValueKind.Null)
                    permanent = muted;
                else if (until.ValueKind == JsonValueKind.String &&
                         DanmakuMuteState.TryParseTimestamp(until.GetString() ?? string.Empty, out DateTimeOffset parsed))
                    expiresAt = parsed;
            }
            string sanctionSpan = ReadString(reply.Body, "sanction", "duration");
            if (permanent && sanctionSpan.Length == 0)
                sanctionSpan = "permanent";
            string note = ReadString(reply.Body, "sanction", "reason");
            _log.Info($"人工复核：{messageId} → {status}（{verb}{(span.Length > 0 ? " · " + span : string.Empty)}）");
            return new DanmakuWordDecisionResult(true, status, muted, permanent, expiresAt, sanctionSpan, note,
                string.Empty, DanmakuAdminOutcome.Ok);
        }

        return new DanmakuWordDecisionResult(false, string.Empty, false, false, null, string.Empty, string.Empty,
            "复核请求已失效，请重试一次", DanmakuAdminOutcome.StaleRequest);
    }

    /// <summary>
    /// 造一条实时订阅（SSE → 轮询降级）。工厂放在动作层：账号 / 日志 / 控制台源都在这一侧，
    /// 浮层不用再摸 <see cref="IPluginAccount"/>。
    /// </summary>
    internal DanmakuModerationStream CreateModerationStream(Func<bool> quiet, Func<Action, bool> post) =>
        new(this, _account, _log, quiet, post);

    private static DanmakuMuteRecord? TryReadMute(string json, string name)
    {
        if (!TryReadProperty(json, name, out JsonElement nested) || nested.ValueKind != JsonValueKind.Object)
            return null;
        return DanmakuMuteRecord.TryParse(nested, out DanmakuMuteRecord? record) ? record : null;
    }

    private DanmakuSendResult InterpretSend(HttpReply reply, bool usedAccount)
    {
        string code = ReadString(reply.Body, "code");
        switch (reply.Status)
        {
            case 201:
            {
                DanmakuMessage? message = TryReadMessage(reply.Body, string.Empty);
                if (message is null)
                    return Failure(DanmakuSendOutcome.Rejected, "服务端说发布成功，但消息结构不认识", "unknown_message");

                string botStatus = ReadString(reply.Body, "botReply", "status");
                if (botStatus.Length > 0)
                    _log.Info($"哦鲸鲸：{botStatus}" + (botStatus == "cooldown"
                        ? $"（{ReadInt(reply.Body, "botReply", "retryAfter", 0)} 秒后可再问）"
                        : string.Empty));

                // 服务端回执里带着身份标记（staff / member / sponsor / admin）就说明这条是以
                // 账号身份发出去的：回执交给 UI 去画自己的徽章，这里只说有或没有。
                string badge = IdentityBadgeOf(message);
                if (badge.Length > 0)
                    _log.Info($"服务端回执带账号身份：{badge}（自己的弹幕会按该身份显示）");
                else if (usedAccount)
                    _log.Warn("账号通道已带身份，但回执里没有身份标记：站点可能还按游客处理");

                return new DanmakuSendResult(DanmakuSendOutcome.Sent, "已发布")
                {
                    Message = message,
                    CooldownSeconds = reply.CooldownSeconds,
                    BotReplyStatus = botStatus,
                    UsedAccount = usedAccount,
                    AccountBadge = badge,
                };
            }
            case 202:
                return new DanmakuSendResult(DanmakuSendOutcome.PendingReview, "正文含链接，正在复核")
                {
                    ReviewToken = ReadString(reply.Body, "token"),
                    CooldownSeconds = reply.CooldownSeconds,
                };
            case 400:
                return Failure(DanmakuSendOutcome.Rejected, ErrorText(reply.Body, "发送请求有误"),
                    code.Length > 0 ? code : "invalid_request");
            case 401:
                return Failure(DanmakuSendOutcome.Rejected,
                    usedAccount ? "账号登录已过期，请重新登录启动器账号" : ErrorText(reply.Body, "身份认证失败"),
                    code.Length > 0 ? code : "auth_expired");
            case 403:
                return code != "muted"
                    ? Failure(DanmakuSendOutcome.Rejected, ErrorText(reply.Body, "这条弹幕不让发"), code)
                    : MutedResult(reply, code);
            case 409:
                return code switch
                {
                    "stale_request" => Failure(DanmakuSendOutcome.StaleRequest,
                        ErrorText(reply.Body, "弹幕请求已失效"), code),
                    "mention_unavailable" => Failure(DanmakuSendOutcome.MentionUnavailable,
                        ErrorText(reply.Body, "@ 的对象已不可用"), code),
                    "reply_unavailable" => Failure(DanmakuSendOutcome.ReplyUnavailable,
                        ErrorText(reply.Body, "引用的弹幕已不可用"), code),
                    _ => Failure(DanmakuSendOutcome.Rejected, ErrorText(reply.Body, "发送被拒绝"), code),
                };
            case 422:
                return Failure(DanmakuSendOutcome.Rejected, ErrorText(reply.Body, "内容被拦下（屏蔽词或离线镜像）"),
                    code.Length > 0 ? code : "blocked");
            case 429:
                return code == "guest_bot_daily_limit"
                    ? Failure(DanmakuSendOutcome.GuestBotUsed,
                        ErrorText(reply.Body, "游客每天只能 @ 哦鲸鲸 一次"), code, reply.RetryAfterSeconds) with
                    {
                        BlockedUntil = ReadBlockedUntil(reply.Body, "resetAt"),
                    }
                    : Failure(DanmakuSendOutcome.RateLimited,
                        ErrorText(reply.Body, "发得太快（站点限 2 条/分钟）"), code, reply.RetryAfterSeconds);
            case 503:
                return Failure(DanmakuSendOutcome.Unavailable, ErrorText(reply.Body, "服务暂时不可用"), code);
            default:
                return Failure(DanmakuSendOutcome.Rejected,
                    $"{ErrorText(reply.Body, "发送失败")}（HTTP {reply.Status}）", code);
        }
    }

    /// <summary>
    /// 403 <c>muted</c>：站点把「禁到什么时候、是不是社区投票禁的」都放在响应体里
    /// （<c>api/_danmaku.js:584、661、2411、2509</c>：<c>{ error, code:"muted", expiresAt, source? }</c>），
    /// 不读出来 UI 就只能干说一句「被禁言」。
    /// </summary>
    private DanmakuSendResult MutedResult(HttpReply reply, string code)
    {
        DanmakuSendResult result = Failure(DanmakuSendOutcome.Muted, ErrorText(reply.Body, "已被禁言"), code);
        bool community = string.Equals(ReadString(reply.Body, "source"), "community", StringComparison.Ordinal);
        DateTimeOffset? until = ReadBlockedUntil(reply.Body, "expiresAt");
        return until is { } deadline
            ? result with { BlockedUntil = deadline, BlockedCommunity = community }
            : result with { BlockedPermanent = true, BlockedCommunity = community };
    }

    /// <summary>读站点的时间戳字段（<c>expiresAt</c> / <c>resetAt</c>）：认不出来就当作没给。</summary>
    private static DateTimeOffset? ReadBlockedUntil(string body, string name)
    {
        string value = ReadString(body, name);
        return DanmakuMuteState.TryParseTimestamp(value, out DateTimeOffset parsed) ? parsed : null;
    }

    // ---------------------------------------------------------------- 历史

    /// <summary>
    /// 归档历史：站点最近 50 条、按时间倒序、没有分页。返回的也是倒序（新的在前），
    /// <paramref name="limit"/> 只用来少要一点，夹在 1–50。
    /// </summary>
    internal Task<DanmakuHistoryResult> GetHistoryAsync(int limit = MaxHistory, CancellationToken cancel = default) =>
        FetchHistoryAsync("history", limit, MaxHistory, newestFirstAlready: true, cancel);

    /// <summary>
    /// 最近 5 分钟的实时区（站点上限 640 条，按时间正序返回）。这里统一翻成<b>新的在前</b>，
    /// 免得 UI 两处各排一遍。
    /// </summary>
    internal Task<DanmakuHistoryResult> GetRecentAsync(int limit = 120, CancellationToken cancel = default) =>
        FetchHistoryAsync("recent", limit, MaxRecent, newestFirstAlready: false, cancel);

    private async Task<DanmakuHistoryResult> FetchHistoryAsync(string endpoint, int limit, int cap,
        bool newestFirstAlready, CancellationToken cancel)
    {
        int take = limit <= 0 ? cap : Math.Min(limit, cap);
        HttpReply reply = await CallAsync(HttpMethod.Get, $"{BaseUrl}/{endpoint}", null, cancel)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuHistoryResult(false, [], false, reply.Failure);
        if (reply.Status != 200)
            return new DanmakuHistoryResult(false, [], false,
                $"{ErrorText(reply.Body, "取历史失败")}（HTTP {reply.Status}）");

        if (!TryReadMessages(reply.Body, take, out List<DanmakuMessage> messages, out bool partial))
            return new DanmakuHistoryResult(false, [], false, "响应结构不认识（没有 messages 数组）");

        if (!newestFirstAlready)
            messages.Reverse();

        _log.Info($"{endpoint}：{messages.Count} 条（partial={partial.ToString().ToLowerInvariant()}）");
        return new DanmakuHistoryResult(true, messages, partial, string.Empty);
    }

    private static bool TryReadMessages(string json, int take, out List<DanmakuMessage> messages, out bool partial)
    {
        messages = [];
        partial = false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (!root.TryGetProperty("messages", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
                return false;

            partial = root.TryGetProperty("partial", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;

            foreach (JsonElement entry in array.EnumerateArray())
            {
                if (messages.Count >= take)
                    break;
                if (DanmakuMessage.TryParse(entry.GetRawText(), out DanmakuMessage? message) && message is not null)
                    messages.Add(message);
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- @ 补全

    /// <summary>
    /// @ 补全：<c>GET /api/danmaku/mentions?q=</c>。
    ///
    /// <para>空查询也是合法请求：服务端 <c>_danmaku-presence.js:160-183</c> 对 <c>q=</c> 返回在线优先、
    /// 离线在后的候选（含哦鲸鲸），站点也是空字符串直发 —— 所以这里<b>不</b>短路。</para>
    ///
    /// <para>8 秒结果缓存（空查询 5 秒）+ 请求代际防乱序（去抖由 UI 层统一做，避免双重延迟）；
    /// 被后一次顶掉的那次返回 <see cref="DanmakuMentionsOutcome.Superseded"/>（UI 直接忽略即可）。</para>
    /// </summary>
    internal async Task<DanmakuMentionsResult> SearchMentionsAsync(string query, CancellationToken cancel = default)
    {
        string q = (query ?? string.Empty).Trim();
        if (q.Length > MentionQueryLimit)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Ok, [],
                $"查询超过 {MentionQueryLimit} 字，站点只会返回空");

        int generation = Interlocked.Increment(ref _mentionGeneration);
        string cacheKey = $"{BaseUrl}|{AccountChannelActive}|{q}";

        if (TryGetCachedMentions(cacheKey, out DanmakuMentionsResult? cached) && cached is not null)
            return cached;

        HttpReply reply = await CallAsync(HttpMethod.Get,
                $"{BaseUrl}/mentions?q={Uri.EscapeDataString(q)}", null, cancel)
            .ConfigureAwait(false);
        if (Volatile.Read(ref _mentionGeneration) != generation)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Superseded, [], "被更新的一次输入取代");
        if (!reply.Reached)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Offline, [], reply.Failure);
        if (reply.Status != 200)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Unavailable, [],
                $"{ErrorText(reply.Body, "提及候选暂时不可用")}（HTTP {reply.Status}）");
        if (!TryReadMentions(reply.Body, out List<DanmakuMention> entries))
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Unavailable, [], "响应结构不认识（没有 entries 数组）");

        var result = new DanmakuMentionsResult(DanmakuMentionsOutcome.Ok, entries, string.Empty);
        StoreCachedMentions(cacheKey, result);
        return result;
    }

    internal async Task<string> QueryReceiptsAsync(IEnumerable<string> ids, CancellationToken cancel)
    {
        if (!TrustedStream || !IsSignedIn || !CanModerate || StaffRole is not ("owner" or "admin" or "moderator")) return "";
        string list = string.Join(",", ids.Distinct().Take(50).Select(Uri.EscapeDataString));
        if (list.Length == 0) return "";
        var reply = await CallAsync(HttpMethod.Get, AdminUrl("receipts?ids=" + list), null, cancel, true).ConfigureAwait(false);
        if (reply.Status is 401 or 403) ApplyModerationCapability(false, "", false, "receipt");
        return reply.Status == 200 ? reply.Body : "";
    }

    internal bool TrustedStream => IsOfficialOrLoopback(BaseUrl);

    internal async Task<bool> ReceiptAsync(string id, bool deferred, CancellationToken cancel)
    {
        if (!TrustedStream) return false;
        bool launcher = IsSignedIn;
        string url = launcher ? $"{ConsoleOrigin}/api/launcher/danmaku/receipt" : BaseUrl + "/receipt";
        string json = JsonSerializer.Serialize(new { messageId = id, state = deferred ? "deferred" : "received" });
        var reply = await CallAsync(HttpMethod.Post, url, json, cancel, launcher).ConfigureAwait(false);
        if (!reply.Reached && !cancel.IsCancellationRequested)
            reply = await CallAsync(HttpMethod.Post, url, json, cancel, launcher).ConfigureAwait(false);
        return reply.Status == 200 && ReadBool(reply.Body, "own", false);
    }

    private static bool TryReadMentions(string json, out List<DanmakuMention> entries)
    {
        entries = [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!document.RootElement.TryGetProperty("entries", out JsonElement array) ||
                array.ValueKind != JsonValueKind.Array)
                return false;

            foreach (JsonElement entry in array.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;
                if (!entry.TryGetProperty("uid", out var rawUid) || rawUid.ValueKind != JsonValueKind.Number ||
                    !rawUid.TryGetInt64(out long uid) || uid >= 9007199254740991L) continue;
                string nickname = ReadString(entry, "nickname");
                if (uid < 0 || nickname.Length == 0)
                    continue;
                string avatarRaw = ReadString(entry, "avatar");
                string avatar = IsLowerHex(avatarRaw, 32) ? avatarRaw : string.Empty;
                entries.Add(new DanmakuMention(
                    uid,
                    nickname,
                    ReadString(entry, "type"),
                    entry.TryGetProperty("online", out JsonElement online) && online.ValueKind == JsonValueKind.True,
                    ReadString(entry, "unavailableReason"),
                    avatar,
                    ReadString(entry, "staff")));
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool TryGetCachedMentions(string query, out DanmakuMentionsResult? result)
    {
        lock (_gate)
        {
            if (_mentionCache.TryGetValue(query, out MentionCacheEntry entry))
            {
                if (Environment.TickCount64 < entry.ExpiresAt)
                {
                    result = entry.Result;
                    return true;
                }
                _mentionCache.Remove(query);
            }
        }
        result = null;
        return false;
    }

    private void StoreCachedMentions(string query, DanmakuMentionsResult result)
    {
        // 缓存键是 BaseUrl|账号通道|查询；查询本身在最后一段，空查询要按更短的寿命存。
        bool emptyQuery = query.EndsWith("|", StringComparison.Ordinal);
        TimeSpan lifetime = emptyQuery ? MentionCacheLifetimeEmpty : MentionCacheLifetime;
        lock (_gate)
        {
            if (_mentionCache.Count >= MentionCacheEntries)
                _mentionCache.Clear();
            _mentionCache[query] = new MentionCacheEntry(result,
                Environment.TickCount64 + (long)lifetime.TotalMilliseconds);
        }
    }

    // ---------------------------------------------------------------- HTTP

    /// <summary>
    /// 发一次请求。<paramref name="useAccount"/> 为真时使用独立的 <see cref="_accountClient"/>（带账号身份）；
    /// 否则使用独立的 <see cref="_anonClient"/>（保留公开通道 Cookie 容器）。两者严格隔离，绝不混用。
    /// </summary>
    private async Task<HttpReply> CallAsync(HttpMethod method, string url, string? json, CancellationToken cancel,
        bool useAccount = false)
    {
        if (_disposed)
            return new HttpReply(0, string.Empty, 0, 0, "动作层已关闭");

        var session = Network.Session;
        if (session.IsCancellationRequested)
            return new HttpReply(0, string.Empty, 0, 0, "离线模式");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel, session);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            HttpClient? client = ResolveClient(useAccount);
            if (client is null)
                return new HttpReply(401, "{\"error\":\"账号未登录或令牌不可用\"}", 0, 0, string.Empty);

            using var request = new HttpRequestMessage(method, url);
            if (json is not null)
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            long? declared = response.Content.Headers.ContentLength;
            if (declared is > MaxResponseBytes)
                return new HttpReply((int)response.StatusCode, string.Empty, 0, 0, "响应过大，已丢弃");

            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxResponseBytes)
                    return new HttpReply((int)response.StatusCode, string.Empty, 0, 0, "响应过大，已丢弃");
                ms.Write(buffer, 0, read);
            }
            string body = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);

            return new HttpReply((int)response.StatusCode, body,
                ReadRetryAfter(response), ReadCooldown(response), string.Empty);
        }
        catch (OperationCanceledException)
        {
            return new HttpReply(0, string.Empty, 0, 0,
                cancel.IsCancellationRequested || session.IsCancellationRequested ? "已取消" : $"请求超时（{RequestTimeout.TotalSeconds:0} 秒）");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                                          or ObjectDisposedException or UriFormatException or NotSupportedException)
        {
            return new HttpReply(0, string.Empty, 0, 0, $"{error.GetType().Name}：{error.Message}");
        }
    }

    private HttpClient? ResolveClient(bool useAccount)
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DanmakuActions));

            if (useAccount)
            {
                if (_account is null)
                    return null;
                if (_accountClient is not null)
                    return _accountClient;
                HttpClient? created = _account.CreateAuthorizedClient();
                if (created is not null)
                {
                    _accountClient = created;
                    return created;
                }
                if (!_accountFallbackLogged)
                {
                    _accountFallbackLogged = true;
                    _log.Warn("账号通道：拿不到带账号身份的客户端（未登录 / 会话没有令牌）");
                }
                return null;
            }

            return _anonClient ??= _http.CreateClient();
        }
    }

    private static int ReadRetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? hint = response.Headers.RetryAfter;
        if (hint?.Delta is { } delta)
            return (int)Math.Clamp(delta.TotalSeconds, 0, 3600);
        if (hint?.Date is { } date)
            return (int)Math.Clamp((date - DateTimeOffset.UtcNow).TotalSeconds, 0, 3600);
        return 0;
    }

    private static int ReadCooldown(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Danmaku-Cooldown", out IEnumerable<string>? values)
            ? int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? Math.Clamp(value, 0, 300)
                : 0
            : 0;

    // ---------------------------------------------------------------- 小工具

    private string LoadOrCreateClientId()
    {
        string stored = _store.Get(ClientIdSettingKey, string.Empty).Trim().ToLowerInvariant();
        if (IsLowerHex(stored, 32))
            return stored;

        string created = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _store.Set(ClientIdSettingKey, created);
        _store.Save();   // 立刻落盘：下个会话还是同一个身份，别让点赞数每次重新开始
        _log.Info("已生成点赞用的 clientId（32 位十六进制，已写进插件设置）");
        return created;
    }

    /// <summary>弹幕流地址 → 接口根地址：<c>https://host/api/danmaku/events</c> → <c>https://host/api/danmaku</c>。</summary>
    private static string ResolveBaseUrl(string streamUrl)
    {
        if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out Uri? parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
            return FallbackBaseUrl;

        string path = parsed.AbsolutePath;
        int cut = path.IndexOf("/events", StringComparison.OrdinalIgnoreCase);
        if (cut > 0)
            path = path[..cut];
        else
        {
            cut = path.IndexOf("/api/danmaku", StringComparison.OrdinalIgnoreCase);
            path = cut >= 0 ? path[..(cut + "/api/danmaku".Length)] : "/api/danmaku";
        }

        string trimmed = path.TrimEnd('/');
        return parsed.GetLeftPart(UriPartial.Authority) + (trimmed.Length > 0 ? trimmed : "/api/danmaku");
    }

    private static string ResolveConsoleOrigin(string activeBaseUrl)
    {
        string? env = Environment.GetEnvironmentVariable("LAUNCHER_AUTH_ORIGIN")?.Trim();
        if (!string.IsNullOrEmpty(env) && Uri.TryCreate(env, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            return uri.GetLeftPart(UriPartial.Authority);
        if (Uri.TryCreate(activeBaseUrl, UriKind.Absolute, out Uri? activeUri))
        {
            if (string.Equals(activeUri.Host, "vix.ramirinko.top", StringComparison.OrdinalIgnoreCase))
                return MirrorOrigin;
            if (string.Equals(activeUri.Host, "vi.ramirinko.cc", StringComparison.OrdinalIgnoreCase))
                return "https://vi.ramirinko.cc";
            if (string.Equals(activeUri.Host, "156.233.227.16", StringComparison.OrdinalIgnoreCase))
                return "https://156.233.227.16";
        }
        return DefaultConsoleOrigin;
    }

    private static bool IsOfficialOrLoopback(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri))
            return false;
        if (uri.IsLoopback)
            return true;
        if (string.Equals(uri.Host, "vi.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "vix.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "vi.ramirinko.cc", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "156.233.227.16", StringComparison.OrdinalIgnoreCase))
            return true;
        string? siteEnv = Environment.GetEnvironmentVariable("LAUNCHER_SITE_ORIGIN")?.Trim();
        if (!string.IsNullOrEmpty(siteEnv) && Uri.TryCreate(siteEnv, UriKind.Absolute, out Uri? siteUri) &&
            string.Equals(uri.Host, siteUri.Host, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
                list.Add(value);
        }
        return list;
    }

    private static string HostOf(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? parsed) ? parsed.Host : baseUrl;

    private static bool IsLowerHex(string value, int length)
    {
        if (value.Length != length)
            return false;
        foreach (char c in value)
        {
            if (c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
                continue;
            return false;
        }
        return true;
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string ReadString(string json, string name)
    {
        string? value = TryReadProperty(json, name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
        return value ?? string.Empty;
    }

    private static string ReadString(string json, string parent, string name)
    {
        if (!TryReadProperty(json, parent, out JsonElement root) || root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            return string.Empty;
        return value.GetString() ?? string.Empty;
    }

    private static int ReadInt(string json, string name, int fallback) =>
        TryReadProperty(json, name, out JsonElement element) && element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt32(out int value)
            ? value
            : fallback;

    private static bool ReadBool(string json, string name, bool fallback) =>
        TryReadProperty(json, name, out JsonElement element) && element.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? element.GetBoolean()
            : fallback;

    private static int ReadInt(string json, string parent, string name, int fallback)
    {
        if (!TryReadProperty(json, parent, out JsonElement root) || root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt32(out int value))
            return fallback;
        return value;
    }

    private static int ReadInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt32(out int value)
            ? value
            : fallback;

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? string.Empty
            : string.Empty;

    private static bool TryReadProperty(string json, string name, out JsonElement element)
    {
        element = default;
        if (json.Length == 0)
            return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!document.RootElement.TryGetProperty(name, out JsonElement found))
                return false;
            element = found.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static DanmakuMessage? TryReadMessage(string json, string name)
    {
        if (name.Length > 0)
        {
            if (!TryReadProperty(json, name, out JsonElement nested))
                return null;
            return DanmakuMessage.TryParse(nested.GetRawText(), out DanmakuMessage? inner) ? inner : null;
        }
        return DanmakuMessage.TryParse(json, out DanmakuMessage? message) ? message : null;
    }

    private static string ErrorText(string json, string fallback)
    {
        string error = ReadString(json, "error");
        return error.Length > 0 ? error : fallback;
    }

    private static DanmakuSendResult Failure(DanmakuSendOutcome outcome, string detail, string code = "",
        int retryAfter = 0) =>
        new(outcome, detail) { Code = code, RetryAfterSeconds = retryAfter };

    /// <summary>
    /// 回执里的身份标记。staff 是站点给的角色串（owner / admin / moderator），
    /// 其余是布尔标记；都没有就是游客，返回空串。
    /// </summary>
    private static string IdentityBadgeOf(DanmakuMessage message)
    {
        if (message.Staff.Length > 0)
            return message.Staff;
        if (message.Admin)
            return "admin";
        if (message.Sponsor)
            return "sponsor";
        if (message.Member)
            return "member";
        return string.Empty;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Network.Dispose();
        if (_account is not null && _accountChanged is not null)
        {
            try
            {
                _account.Changed -= _accountChanged;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                // 宿主已经拆掉了：订阅源没了，不摘也不会有泄漏。
            }
        }
        HttpClient? anon;
        HttpClient? accountClient;
        lock (_gate)
        {
            anon = _anonClient;
            accountClient = _accountClient;
            _anonClient = null;
            _accountClient = null;
            _likeStamps.Clear();
            _likedIds.Clear();
            _mentionCache.Clear();
        }
        DisposeClientSafe(anon);
        DisposeClientSafe(accountClient);
    }

    private readonly record struct HttpReply(int Status, string Body, int RetryAfterSeconds, int CooldownSeconds,
        string Failure)
    {
        internal bool Reached => Failure.Length == 0;
    }

    private readonly record struct MentionCacheEntry(DanmakuMentionsResult Result, long ExpiresAt);
}

/// <summary>点赞的结果。<see cref="DanmakuLikeOutcome.Liked"/> 和 <see cref="DanmakuLikeOutcome.AlreadyLiked"/> 都算成功。</summary>
internal enum DanmakuLikeOutcome
{
    /// <summary>这次点上了。</summary>
    Liked,

    /// <summary>服务端说本机已经点过（幂等返回当前计数）。</summary>
    AlreadyLiked,

    /// <summary>404：这条已经过期或下架。</summary>
    Expired,

    /// <summary>403：系统消息 / AI 以外的带身份消息不能点。</summary>
    Blocked,

    /// <summary>429：服务端限流（1000ms 内 30 次）。</summary>
    RateLimited,

    /// <summary>本地节流窗口排不进队（连点太多）。</summary>
    ThrottledLocally,

    /// <summary>503：实时区关了或镜像离线。</summary>
    Unavailable,

    /// <summary>400：编号或 clientId 不合规。</summary>
    Invalid,

    /// <summary>没连上（超时 / 代理断 / DNS）。</summary>
    Offline,
}

/// <summary>一次点赞的结果。失败时 <see cref="Detail"/> 是给人看的中文原因。</summary>
internal sealed record DanmakuLikeResult(
    DanmakuLikeOutcome Outcome,
    int Count,
    int RetryAfterSeconds,
    string Detail)
{
    internal bool Ok => Outcome is DanmakuLikeOutcome.Liked or DanmakuLikeOutcome.AlreadyLiked;
}

/// <summary>发送的结果分类。每一种 UI 都能给一句不同的话，而不是统一「发送失败」。</summary>
internal enum DanmakuSendOutcome
{
    /// <summary><c>allowSend</c> 没开：一个请求都没发。</summary>
    Disabled,

    /// <summary>201：发出去了。</summary>
    Sent,

    /// <summary>202：正文含链接，等复核（拿 <see cref="DanmakuSendResult.ReviewToken"/> 去轮询）。</summary>
    PendingReview,

    /// <summary>429：发得太快（站点 2 条/分钟、间隔 5 秒）。</summary>
    RateLimited,

    /// <summary>429 + <c>guest_bot_daily_limit</c>：游客今天的 @哦鲸鲸 用完了。</summary>
    GuestBotUsed,

    /// <summary>409 <c>stale_request</c>：nonce 失效，已自动重试一次仍失败。</summary>
    StaleRequest,

    /// <summary>409 <c>mention_unavailable</c>：@ 的人已经不在线 / uid 对不上。</summary>
    MentionUnavailable,

    /// <summary>409 <c>reply_unavailable</c>：引用的那条没了。</summary>
    ReplyUnavailable,

    /// <summary>403 <c>muted</c>：被禁言到某个时间。</summary>
    Muted,

    /// <summary>其它 4xx：屏蔽词、正文不合规、站点的拒绝。</summary>
    Rejected,

    /// <summary>503：实时区关闭 / 镜像离线 / 复核不可用。</summary>
    Unavailable,

    /// <summary>没连上（超时 / 代理断 / DNS）。</summary>
    Offline,
}

/// <summary>一次发送的结果。</summary>
internal sealed record DanmakuSendResult(DanmakuSendOutcome Outcome, string Detail)
{
    /// <summary>201 时真正的消息（带 id，可以拿去点赞 / 引用）。</summary>
    internal DanmakuMessage? Message { get; init; }

    /// <summary>202 时拿它去 <see cref="DanmakuActions.GetReviewAsync"/> 轮询。</summary>
    internal string ReviewToken { get; init; } = string.Empty;

    /// <summary>站点给的错误码（<c>stale_request</c> / <c>muted</c> / <c>guest_bot_daily_limit</c> …）。</summary>
    internal string Code { get; init; } = string.Empty;

    /// <summary>服务端建议等几秒（429 的 Retry-After）。</summary>
    internal int RetryAfterSeconds { get; init; }

    /// <summary>
    /// 「到什么时候为止不能发」：403 <c>muted</c> 的 <c>expiresAt</c>，或 429
    /// <c>guest_bot_daily_limit</c> 的 <c>resetAt</c>。UI 用它算解除时间与倒计时。
    /// </summary>
    internal DateTimeOffset? BlockedUntil { get; init; }

    /// <summary>站点说这次禁言<b>没有</b>到期时间（<c>expiresAt:null</c>）= 永久封禁。</summary>
    internal bool BlockedPermanent { get; init; }

    /// <summary>这次禁言来自社区投票（站点 <c>source:"community"</c>），不是管理员直接封的。</summary>
    internal bool BlockedCommunity { get; init; }

    /// <summary>站点发间隔限制（<c>X-Danmaku-Cooldown</c> 头，秒）。</summary>
    internal int CooldownSeconds { get; init; }

    /// <summary>201 里 <c>botReply.status</c>：<c>busy</c> / <c>unavailable</c> / <c>cooldown</c>，空 = 没提哦鲸鲸。</summary>
    internal string BotReplyStatus { get; init; } = string.Empty;

    /// <summary>这条是不是走账号通道发出去的（设置 <c>useAccount</c> 开着且已登录）。</summary>
    internal bool UsedAccount { get; init; }

    /// <summary>这条是不是走启动器控制台 <c>/api/launcher/danmaku/*</c> 通道（用于 202 复核走同一路由）。</summary>
    internal bool UsedLauncherChannel { get; init; }

    /// <summary>
    /// 回执里的身份标记（<c>owner</c> / <c>admin</c> / <c>moderator</c> / <c>member</c> / <c>sponsor</c>），
    /// 空 = 游客身份。UI 用它在自己的弹幕名称旁画徽章。
    /// </summary>
    internal string AccountBadge { get; init; } = string.Empty;

    /// <summary>是不是因为 409 重新取过 nonce。</summary>
    internal bool Retried { get; init; }

    internal bool Ok => Outcome == DanmakuSendOutcome.Sent;
}

/// <summary>链接复核的一次查询结果（202 之后轮询用）。</summary>
internal sealed record DanmakuReviewResult(
    bool Ok,
    string State,
    DanmakuMessage? Message,
    string Code,
    int RetryAfterSeconds,
    string Detail)
{
    internal bool IsPending => string.Equals(State, "pending", StringComparison.Ordinal);
    internal bool IsApproved => string.Equals(State, "approved", StringComparison.Ordinal);
    internal bool IsRejected => string.Equals(State, "rejected", StringComparison.Ordinal);
}

/// <summary>历史 / 最近。<see cref="Messages"/> 一律新的在前。</summary>
internal sealed record DanmakuHistoryResult(
    bool Ok,
    IReadOnlyList<DanmakuMessage> Messages,
    bool Partial,
    string Detail);

/// <summary>
/// 一个 @ 候选。字段对齐站点 <c>danmaku-mentions.js:99-109</c>：<c>type</c>（<c>bot</c> / <c>account</c>）、
/// <c>uid</c>、<c>nickname</c>、<c>avatar</c>（32 位小写 hex，否则空）、<c>online</c>、
/// <c>unavailableReason</c>（只在机器人不可用时给出）。<see cref="Available"/> 是能不能 @ 的判据，
/// <see cref="RoleBadge"/> 是服务端可选的额外身份标记（没有就从 <see cref="IsBot"/> 推）。
/// </summary>
internal sealed record DanmakuMention(
    long Uid,
    string Nickname,
    string Type,
    bool Online,
    string UnavailableReason,
    string Avatar = "",
    string RoleBadge = "")
{
    /// <summary>哦鲸鲸：站点给的 <c>type:"bot"</c> 或 uid 0。</summary>
    internal bool IsBot => Uid == DanmakuActions.BotUid ||
                           string.Equals(Type, "bot", StringComparison.OrdinalIgnoreCase);

    /// <summary>能不能 @（在线的账号 / 就绪的机器人）。</summary>
    internal bool Available => Online && UnavailableReason.Length == 0;

    /// <summary>显示用身份标记（哦鲸鲸 = 弹幕纪委）；服务端给了就用它的，否则由 <see cref="IsBot"/> 推。</summary>
    internal string Badge => RoleBadge.Length > 0 ? RoleBadge : IsBot ? "bot" : string.Empty;
}

/// <summary>启动器账号弹幕外观偏好（<c>GET /api/launcher/preferences</c>）。</summary>
internal sealed record DanmakuPreferencesResult(
    bool Ok,
    IReadOnlyList<string> Colors,
    IReadOnlyList<string> RankTags,
    IReadOnlyList<string> Bundles,
    string SelectedColor,
    IReadOnlyList<string>? SelectedRankTags,
    string Detail);

/// <summary>
/// 保存账号弹幕外观偏好的结果（<c>PUT /api/launcher/preferences</c>）。
/// <see cref="Reached"/> 区分"没连上"与"服务器回了错"；<see cref="Retryable"/> 说这一笔值不值得排队重发。
/// </summary>
internal sealed record DanmakuPreferencesSaveResult(bool Ok, string Detail)
{
    /// <summary>请求真的到了服务器（有 HTTP 状态码）。false = 超时 / 代理断 / DNS。</summary>
    internal bool Reached { get; init; } = true;

    /// <summary>HTTP 状态码；没连上时为 0。</summary>
    internal int Status { get; init; }

    /// <summary>值得排队重发（离线 / 408 / 429 / 5xx）。收到 400 / 401 / 403 时不排队。</summary>
    internal bool Retryable { get; init; }

    /// <summary>这一笔已经排进"待同步"队列：界面如实说"恢复后自动同步"，不回滚玩家的选择。</summary>
    internal bool Queued { get; init; }

    /// <summary>服务器回执里确认过的颜色 id（成功且回执可读时才有）。</summary>
    internal string SavedColor { get; init; } = string.Empty;

    /// <summary>服务器回执里确认过的身份标签；null = 站点"自动"档。</summary>
    internal IReadOnlyList<string>? SavedRankTags { get; init; }
}

/// <summary>@ 补全的结果分类。</summary>
internal enum DanmakuMentionsOutcome
{
    /// <summary>拿到了（可能是空列表）。</summary>
    Ok,

    /// <summary>被后一次输入顶掉了：UI 忽略即可，不是错误。</summary>
    Superseded,

    /// <summary>503 / 结构不认识。</summary>
    Unavailable,

    /// <summary>没连上（超时 / 代理断 / DNS）。</summary>
    Offline,
}

/// <summary>一次 @ 补全的结果。</summary>
internal sealed record DanmakuMentionsResult(
    DanmakuMentionsOutcome Outcome,
    IReadOnlyList<DanmakuMention> Entries,
    string Detail);

/// <summary>管理动作失败到哪一步：UI 靠它决定说哪句话、要不要再试、要不要关掉入口。</summary>
internal enum DanmakuAdminOutcome
{
    /// <summary>成了。</summary>
    Ok,

    /// <summary>400 / 415：请求本身不合法（时长档位、UUID、动作名）。</summary>
    Rejected,

    /// <summary>401：账号登录过期，需要重新登录。</summary>
    Unauthorized,

    /// <summary>402 / 403：账号没有弹幕管理权限（或服务端要求付费/白名单）。</summary>
    NotPermitted,

    /// <summary>404：这条记录已经不在了（不是接口缺失）。</summary>
    NotFound,

    /// <summary>409：这条记录正被别的操作处理 / 已经处理过。</summary>
    Conflict,

    /// <summary>409 <c>stale_request</c>：一次性 nonce 失效，重取一次即可。</summary>
    StaleRequest,

    /// <summary>429：管理操作太频繁。</summary>
    RateLimited,

    /// <summary>5xx / 结构不认识：服务端暂时不可用。</summary>
    Unavailable,

    /// <summary>没连上（超时 / 代理断 / DNS）。</summary>
    Offline,

    /// <summary>404 / 405：<c>/api/launcher/danmaku/admin/*</c> 还没在服务端开放。</summary>
    NotDeployed,
}

/// <summary>管理 nonce 的取用结果（写操作前必过的一道门）。</summary>
internal sealed record DanmakuAdminNonceResult(bool Ok, string Nonce, string Detail, DanmakuAdminOutcome Outcome);

/// <summary>封禁一条弹幕的结果（<c>POST /admin/mutes</c> 的 <c>{ mute }</c>）。</summary>
internal sealed record DanmakuMuteActionResult(bool Ok, DanmakuMuteRecord? Mute, string Detail, DanmakuAdminOutcome Outcome);

/// <summary>解除一条禁言的结果。</summary>
internal sealed record DanmakuLiftMuteResult(bool Ok, string Detail, DanmakuAdminOutcome Outcome);

/// <summary>生效中的禁言列表。</summary>
internal sealed record DanmakuMutesResult(
    bool Ok,
    IReadOnlyList<DanmakuMuteRecord> Mutes,
    string Detail,
    DanmakuAdminOutcome Outcome);

/// <summary>
/// 一条生效中的禁言（站点 <c>mutes.list()</c> 的公开投影）：
/// <c>{ id, duration, createdAt, expiresAt, message:{ id, text, createdAt } }</c>。
/// <see cref="ExpiresAt"/> 为 null 就是永久禁言（站点用 <c>expiresAt:null</c> 表达）。
/// </summary>
internal sealed record DanmakuMuteRecord(
    string Id,
    string Duration,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    string MessageId,
    string MessageText)
{
    internal bool Permanent => ExpiresAt is null;

    internal static bool TryParse(JsonElement entry, out DanmakuMuteRecord? record)
    {
        record = null;
        if (entry.ValueKind != JsonValueKind.Object)
            return false;
        string id = DanmakuAdminJson.Text(entry, "id");
        if (id.Length == 0)
            return false;

        DateTimeOffset? expiresAt = null;
        if (entry.TryGetProperty("expiresAt", out JsonElement expires) && expires.ValueKind == JsonValueKind.String &&
            DanmakuMuteState.TryParseTimestamp(expires.GetString() ?? string.Empty, out DateTimeOffset parsedExpires))
            expiresAt = parsedExpires;
        DateTimeOffset? createdAt = null;
        if (entry.TryGetProperty("createdAt", out JsonElement created) && created.ValueKind == JsonValueKind.String &&
            DanmakuMuteState.TryParseTimestamp(created.GetString() ?? string.Empty, out DateTimeOffset parsedCreated))
            createdAt = parsedCreated;

        string messageId = string.Empty;
        string text = string.Empty;
        if (entry.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.Object)
        {
            messageId = DanmakuAdminJson.Text(message, "id");
            text = DanmakuAdminJson.Text(message, "text");
        }

        record = new DanmakuMuteRecord(id, DanmakuAdminJson.Text(entry, "duration"), createdAt, expiresAt, messageId, text);
        return true;
    }
}

/// <summary>
/// 一条人工复核记录（站点 <c>wordReviewEventRecord</c> 的公开投影）：
/// <c>{ id, status, receivedAt, reason, matchedWordKey?, decidedAt?, sanction?, message:{ id, text, createdAt, nickname? } }</c>。
/// <see cref="SanctionExpiresAt"/> 为 null 且 <see cref="SanctionMuted"/> 为真 = 永久禁言。
/// </summary>
internal sealed record DanmakuWordReview(
    string Id,
    string Status,
    DateTimeOffset? ReceivedAt,
    string Reason,
    string MatchedWord,
    DateTimeOffset? DecidedAt,
    bool Sanctioned,
    bool SanctionMuted,
    string SanctionDuration,
    DateTimeOffset? SanctionExpiresAt,
    string MessageId,
    string MessageText,
    string Author)
{
    internal bool IsPending => string.Equals(Status, "pending", StringComparison.Ordinal);
    internal bool IsReleased => string.Equals(Status, "released", StringComparison.Ordinal);
    internal bool IsBanned => string.Equals(Status, "banned", StringComparison.Ordinal);

    /// <summary>永久禁言：有 sanction、确实禁言、且没有到期时间。</summary>
    internal bool Permanent => Sanctioned && SanctionMuted && SanctionExpiresAt is null;

    /// <summary>封禁了但没禁言（保护账号 / 已经在禁言中 / 拿不到对象）。</summary>
    internal bool BanWithoutMute => IsBanned && Sanctioned && !SanctionMuted;

    internal static bool TryParse(JsonElement entry, out DanmakuWordReview? record)
    {
        record = null;
        if (entry.ValueKind != JsonValueKind.Object)
            return false;
        string id = DanmakuAdminJson.Text(entry, "id");
        if (id.Length == 0)
            return false;

        DateTimeOffset? receivedAt = null;
        if (entry.TryGetProperty("receivedAt", out JsonElement received) && received.ValueKind == JsonValueKind.String &&
            DanmakuMuteState.TryParseTimestamp(received.GetString() ?? string.Empty, out DateTimeOffset parsedReceived))
            receivedAt = parsedReceived;
        DateTimeOffset? decidedAt = null;
        if (entry.TryGetProperty("decidedAt", out JsonElement decided) && decided.ValueKind == JsonValueKind.String &&
            DanmakuMuteState.TryParseTimestamp(decided.GetString() ?? string.Empty, out DateTimeOffset parsedDecided))
            decidedAt = parsedDecided;

        bool sanctioned = false;
        bool muted = false;
        string duration = string.Empty;
        DateTimeOffset? expiresAt = null;
        if (entry.TryGetProperty("sanction", out JsonElement sanction) && sanction.ValueKind == JsonValueKind.Object)
        {
            sanctioned = true;
            muted = sanction.TryGetProperty("muted", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
            duration = DanmakuAdminJson.Text(sanction, "duration");
            if (sanction.TryGetProperty("expiresAt", out JsonElement until) && until.ValueKind == JsonValueKind.String &&
                DanmakuMuteState.TryParseTimestamp(until.GetString() ?? string.Empty, out DateTimeOffset parsedUntil))
                expiresAt = parsedUntil;
        }

        string messageId = string.Empty;
        string text = string.Empty;
        string author = string.Empty;
        if (entry.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.Object)
        {
            messageId = DanmakuAdminJson.Text(message, "id");
            text = DanmakuAdminJson.Text(message, "text");
            author = DanmakuAdminJson.Text(message, "nickname");
        }

        record = new DanmakuWordReview(id, DanmakuAdminJson.Text(entry, "status"), receivedAt,
            DanmakuAdminJson.Text(entry, "reason"), DanmakuAdminJson.Text(entry, "matchedWordKey"), decidedAt,
            sanctioned, muted, duration, expiresAt, messageId, text, author);
        return true;
    }
}

/// <summary>
/// 管理记录解析用的小工具：<see cref="DanmakuMuteRecord"/> / <see cref="DanmakuWordReview"/> 是顶层记录类型，
/// 调不到 <see cref="DanmakuActions"/> 里的私有 JSON 助手，所以留一个只有两行的公共取字段函数。
/// </summary>
internal static class DanmakuAdminJson
{
    internal static string Text(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out JsonElement element) &&
        element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? string.Empty
            : string.Empty;
}

/// <summary>一页人工复核记录（游标原样回传，别自己拼）。</summary>
internal sealed record DanmakuWordReviewPage(
    bool Ok,
    IReadOnlyList<DanmakuWordReview> Records,
    string NextCursor,
    bool HasMore,
    string Detail,
    DanmakuAdminOutcome Outcome);

/// <summary>
/// 决断一条待复核的结果。站点在 <c>sanction.muted:false</c> 时会带 <c>reason</c>
/// （<c>protected_sender</c> / <c>already_muted</c> / <c>no_subject</c>）：弹幕封了但没禁言，UI 必须说清。
/// </summary>
internal sealed record DanmakuWordDecisionResult(
    bool Ok,
    string Status,
    bool Muted,
    bool Permanent,
    DateTimeOffset? ExpiresAt,
    string Duration,
    string Note,
    string Detail,
    DanmakuAdminOutcome Outcome);

