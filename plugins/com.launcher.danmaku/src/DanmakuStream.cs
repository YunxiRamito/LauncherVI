using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 站点弹幕流（SSE）客户端。
///
/// 协议就是站点 <c>/api/danmaku/events</c> 说的那套：<c>id:</c> / <c>event:</c> / <c>data:</c>
/// 行，空行分帧，<c>:</c> 开头是心跳注释。匿名可用（服务端发设备 Cookie），这里不碰身份。
///
/// 三条硬性行为：
/// <list type="number">
/// <item>同一轮换源间隔 1 秒，整轮失败后逐步退避到 25 秒。收到数据后重置退避；</item>
/// <item>重连带上 <c>Last-Event-ID</c>，站点会给 15 秒的重放窗口，断一次不丢弹幕；</item>
/// <item>窗口最小化时<b>继续读流</b>（这样 TCP 不会僵死、心跳照收），只是不解析成消息 ——
/// 对应网页那边的 <c>document.hidden</c>。</item>
/// </list>
///
/// 任何网络 / 解析错误都在这里吃掉并记日志，绝不往上抛：弹幕挂了顶多没弹幕，
/// 不能把启动器带崩。
/// </summary>
internal sealed class DanmakuStream : IDisposable
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(25),
    ];

    /// <summary>服务端约每 20 秒发一次 <c>: keepalive</c>；连续 60 秒无数据即判定假死连接并快速重连。</summary>
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(60);
    private const int MaxFrameDataChars = 65_536;

    /// <summary>公开活动载荷允许的最大「本步」跨度（站点 <c>THINKING_TIMEOUT_MS = 125_000</c>）。</summary>
    private const long ThinkingTimeoutMs = 125_000;

    private readonly IPluginLog _log;
    private readonly IHttpAccess _http;
    private readonly DanmakuNetwork _network;
    private readonly Func<string> _url;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lifecycleGate = new();

    private Task _loop = Task.CompletedTask;
    private CancellationTokenSource? _backoffWakeup;
    private bool _networkSubscribed;
    private volatile bool _paused;
    private int _received;
    private int _skippedWhilePaused;
    private string? _lastEventId;
    private string _availability = string.Empty;
    private bool _retryHintLogged;
    private long _serverClockOffsetMs;
    private volatile bool _disposed;
    private static readonly string[] OfficialFailoverHosts =
        ["vi.ramirinko.top", "vix.ramirinko.top", "vi.ramirinko.cc", DirectIp];
    private const string DirectIp = "156.233.227.16";
    private volatile int _failoverStep;

    internal DanmakuStream(IPluginLog log, IHttpAccess http, Func<string> url)
    {
        _log = log;
        _http = http;
        _network = new DanmakuNetwork(http);
        _url = url;
    }

    /// <summary>当前生效的弹幕流地址（优先采用启动器所选连接源，不可达时在 vi/vix/cc 间自动轮换）。</summary>
    internal string ActiveStreamUrl => ResolveActiveStreamUrl(_url(), _failoverStep, PreferredOfficialHost());

    internal static string ResolveActiveStreamUrl(string configuredUrl, bool useMirror)
    {
        if (!useMirror || string.IsNullOrWhiteSpace(configuredUrl))
            return configuredUrl;
        if (Uri.TryCreate(configuredUrl, UriKind.Absolute, out Uri? uri) &&
            string.Equals(uri.Host, "vi.ramirinko.top", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri) { Host = "vix.ramirinko.top" };
            return builder.Uri.AbsoluteUri;
        }
        return configuredUrl;
    }

    internal static string ResolveActiveStreamUrl(string configuredUrl, int failoverStep, string? preferredHost = null)
    {
        if (string.IsNullOrWhiteSpace(configuredUrl) ||
            !Uri.TryCreate(configuredUrl, UriKind.Absolute, out Uri? uri) ||
            !SupportsMirrorFailover(configuredUrl))
            return configuredUrl;

        var ring = new List<string>(OfficialFailoverHosts.Length);
        if (!string.IsNullOrWhiteSpace(preferredHost) &&
            OfficialFailoverHosts.Any(h => string.Equals(h, preferredHost, StringComparison.OrdinalIgnoreCase)))
        {
            ring.Add(preferredHost);
        }
        foreach (string host in OfficialFailoverHosts)
        {
            // IP is only eligible after the launcher selects restricted mode.
            if (host == DirectIp && preferredHost != host) continue;
            if (ring.All(existing => !string.Equals(existing, host, StringComparison.OrdinalIgnoreCase)))
                ring.Add(host);
        }
        string targetHost = ring[((failoverStep % ring.Count) + ring.Count) % ring.Count];
        if (string.Equals(uri.Host, targetHost, StringComparison.OrdinalIgnoreCase))
            return configuredUrl;
        var builder = new UriBuilder(uri) { Host = targetHost };
        return builder.Uri.AbsoluteUri;
    }

    private static string? PreferredOfficialHost() =>
        AppContext.GetData("LauncherVI.PreferredSiteHost") as string;

    private static bool SupportsMirrorFailover(string configuredUrl) =>
        Uri.TryCreate(configuredUrl, UriKind.Absolute, out Uri? uri) &&
        OfficialFailoverHosts.Any(h => string.Equals(h, uri.Host, StringComparison.OrdinalIgnoreCase));

    /// <summary>一条公开弹幕。在后台线程上触发，订阅方自己投递到 UI 线程。</summary>
    internal event Action<DanmakuMessage>? Received;

    /// <summary>
    /// 一条 <c>event: like</c> 帧（别人点了赞 / 自己的点赞被广播回来）。
    /// 同样在后台线程上触发，字段只有「哪条、现在几个赞」。
    /// </summary>
    internal event Action<DanmakuLikeCount>? LikeReceived;

    /// <summary>「哦鲸鲸正在想」的中间态：pending 登记、done 撤销（站点 ai-thinking 事件）。</summary>
    internal event Action<DanmakuThinkingState>? ThinkingChanged;

    /// <summary>一条弹幕被管理员或审核撤回（<c>event: remove</c>）。在后台线程上触发，订阅方自己投递到 UI 线程。</summary>
    internal event Action<string>? Removed;

    /// <summary>实时弹幕区开关变化（<c>event: availability</c>，负载 <c>{ active }</c>）。在后台线程上触发。</summary>
    internal event Action<bool>? AvailabilityChanged;

    /// <summary>弹幕 SSE 连接态变化（true = 已连上，false = 已断开正在重连）。在后台线程上触发。</summary>
    internal event Action<bool>? ConnectionChanged;

    /// <summary>
    /// 「我现在还能不能发言」变了：一帧 <c>event: mute</c>，负载就是站点 <c>sendMuteStatus()</c> 的
    /// <c>{ muted, expiresAt, source? }</c>（<c>_danmaku.js:1335-1342、1576</c> 发出）。
    ///
    /// <para>连接建立时站点只在<b>被禁言</b>的情况下补发一次（<c>open()</c> 里 <c>if (initialMute?.muted)</c>），
    /// 解禁时会推 <c>{ muted:false, expiresAt:null }</c>（<c>liftMute</c> → <c>notify</c>），
    /// 所以「没收到帧」= 维持原状，不是「没被禁言」。</para>
    ///
    /// <para>在后台读流线程上触发，订阅方自己投递到 UI 线程。</para>
    /// </summary>
    internal event Action<DanmakuMuteState>? MuteChanged;

    internal int ReceivedCount => Volatile.Read(ref _received);

    internal void Start()
    {
        lock (_lifecycleGate)
        {
            if (_disposed || !_loop.IsCompleted)
                return;
            if (!_networkSubscribed)
            {
                try
                {
                    NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
                    NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                    _networkSubscribed = true;
                }
                catch (Exception error) when (error is NetworkInformationException or PlatformNotSupportedException)
                {
                    _ = error;
                }
            }
            try
            {
                _loop = Task.Run(() => RunAsync(_cts.Token));
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently.
            }
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (args.IsAvailable)
            WakeReconnect();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args) => WakeReconnect();

    /// <summary>切网 / 休眠唤醒后立刻结束退避等待，不等完 25 秒才重连。</summary>
    private void WakeReconnect()
    {
        CancellationTokenSource? wakeup;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            wakeup = _backoffWakeup;
        }
        try
        {
            wakeup?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Delay already finished.
        }
    }

    private void RaiseConnectionChanged(bool connected)
    {
        if (ConnectionChanged is not { } handler)
            return;
        try
        {
            handler(connected);
        }
        catch (Exception error)
        {
            _log.Error("连接状态投递失败", error);
        }
    }

    /// <summary>最小化 / 恢复。只影响「要不要解析」，连接不动。</summary>
    internal void SetPaused(bool paused)
    {
        if (_paused == paused)
            return;
        _paused = paused;
        _log.Info(paused
            ? "窗口最小化：暂停解析弹幕，连接保持"
            : $"窗口恢复：继续解析弹幕（期间跳过 {Volatile.Read(ref _skippedWhilePaused)} 条）");
    }

    private async Task RunAsync(CancellationToken lifetime)
    {
        int attempt = 0;
        int failedRoutes = 0;
        while (!lifetime.IsCancellationRequested)
        {
            CancellationToken session;
            try { session = await _network.WaitAsync(lifetime).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session);
            var token = connection.Token;
            bool gotData = false;
            bool countFailure = true;
            void MarkConnected()
            {
                if (gotData || token.IsCancellationRequested) return;
                gotData = true;
                RaiseConnectionChanged(true);
                (_http as IProgress<(CancellationToken, bool)>)?.Report((session, true));
            }
            try
            {
                countFailure = await ReadOnceAsync(token, MarkConnected);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                // Cancellation may dispose an active stream before its read sees the token.
            }
            catch (Exception error)
            {
                // HttpRequestException / IOException / UriFormatException … 全是「这一轮没成」。
                _log.Warn($"弹幕流中断：{error.GetType().Name} — {error.Message}");
            }

            if (lifetime.IsCancellationRequested)
                break;

            RaiseConnectionChanged(false);
            if (session.IsCancellationRequested)
            {
                _failoverStep = failedRoutes = attempt = 0;
                continue;
            }
            if (gotData)
            {
                failedRoutes = attempt = 0;
            }
            else if (countFailure)
            {
                int count = SupportsMirrorFailover(_url())
                    ? OfficialFailoverHosts.Length - (PreferredOfficialHost() == DirectIp ? 0 : 1) : 1;
                if (++failedRoutes >= count)
                {
                    failedRoutes = 0;
                    (_http as IProgress<(CancellationToken, bool)>)?.Report((session, false));
                }
                if (count > 1)
                {
                    _failoverStep = (_failoverStep + 1) % count;
                    _log.Info($"弹幕流切换线路：{ActiveStreamUrl}");
                }
            }
            else failedRoutes = 0; // Login, permissions or quota do not prove an outage.
            TimeSpan delay = failedRoutes > 0 ? Backoff[0] : Backoff[attempt];
            if (failedRoutes == 0) attempt = Math.Min(attempt + 1, Backoff.Length - 1);
            _log.Info($"{delay.TotalSeconds:0} 秒后重连弹幕流");

            using var wakeup = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, wakeup.Token);
            lock (_lifecycleGate)
            {
                if (_disposed)
                    break;
                _backoffWakeup = wakeup;
            }
            try
            {
                await Task.Delay(delay, linked.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _failoverStep = failedRoutes = attempt = 0;
                continue;
            }
            catch (OperationCanceledException)
            {
                attempt = 0;
                _log.Info("检测到网络变化，立即重连弹幕流");
            }
            finally
            {
                lock (_lifecycleGate)
                {
                    if (ReferenceEquals(_backoffWakeup, wakeup))
                        _backoffWakeup = null;
                }
            }
        }
        _log.Info($"已断开弹幕流（本次累计收到 {ReceivedCount} 条）");
    }

    /// <summary>读取一次 SSE。收到首个心跳或有效事件才确认连接。返回 false 表示业务拒绝，不计网络故障。</summary>
    private async Task<bool> ReadOnceAsync(CancellationToken token, Action markConnected)
    {
        string url = ActiveStreamUrl;
        using HttpClient client = _http.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        if (_lastEventId is { Length: > 0 } lastId)
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastId);

        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        using HttpResponseMessage response =
            await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, handshake.Token);
        handshake.CancelAfter(Timeout.InfiniteTimeSpan);

        if (!response.IsSuccessStatusCode)
        {
            _log.Warn($"弹幕流握手失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            return (int)response.StatusCode is not (401 or 403 or 429);
        }
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            return true;
        _log.Info($"已连接弹幕流：{url} · HTTP {(int)response.StatusCode} · " +
                  $"{response.Content.Headers.ContentType} · 路由={_http.DescribeRoute()}");
        long clockOffset = response.Headers.Date is DateTimeOffset serverDate
            ? (long)(serverDate - DateTimeOffset.UtcNow).TotalMilliseconds
            : 0;
        Interlocked.Exchange(ref _serverClockOffsetMs, clockOffset);
        DanmakuMuteHub.Reset();

        using Stream body = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: false);

        var data = new StringBuilder();
        bool hasData = false;
        bool frameOversized = false;
        string? eventName = null;
        bool firstLine = true;

        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (!token.IsCancellationRequested)
        {
            idleCts.CancelAfter(ReadIdleTimeout);
            string? line;
            try
            {
                line = await reader.ReadLineAsync(idleCts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                _log.Warn($"弹幕流超过 {ReadIdleTimeout.TotalSeconds:0} 秒无数据或心跳，主动重连");
                break;
            }
            if (line is null)
            {
                _log.Warn("弹幕流被服务端关闭");
                break;
            }
            if (firstLine)
            {
                firstLine = false;
                if (line.Length > 0 && line[0] == '\uFEFF')
                    line = line[1..];
            }

            if (line.Length == 0)
            {
                if (hasData && !frameOversized)
                {
                    if (Dispatch(eventName, data.ToString()))
                        markConnected();
                }
                eventName = null;
                data.Clear();
                hasData = false;
                frameOversized = false;
                continue;
            }

            // ": keepalive" 心跳：说明连接健康，重置退避计数。
            if (line[0] == ':')
            {
                markConnected();
                continue;
            }

            int colon = line.IndexOf(':');
            string field = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' '))
                value = value[1..];

            switch (field)
            {
                case "event":
                    eventName = value;
                    break;
                case "data":
                    if (!frameOversized)
                    {
                        if (data.Length + value.Length + 1 > MaxFrameDataChars)
                        {
                            frameOversized = true;
                            data.Clear();
                            _log.Warn("弹幕流单帧数据超限，已丢弃");
                        }
                        else
                        {
                            if (hasData)
                                data.Append('\n');
                            data.Append(value);
                            hasData = true;
                        }
                    }
                    break;
                case "id":
                    // 断线重放靠它：站点在 Last-Event-ID 上开 15 秒窗口；含 NUL 忽略，空串按规范清空。
                    if (!value.Contains('\0'))
                        _lastEventId = value.Length > 0 ? value : null;
                    break;
                case "retry":
                    // 站点建议 5000ms；本插件用自己的退避表，这里只把建议值记一次，方便对账。
                    if (!_retryHintLogged)
                    {
                        _retryHintLogged = true;
                        _log.Info($"服务端建议重连间隔 {value}ms（插件按整轮换源结果退避）");
                    }
                    break;
            }
        }
        return true;
    }

    /// <summary>处理一帧。返回 true 表示这是一条真弹幕（用于判断「这轮接到过数据」）。</summary>
    private bool Dispatch(string? eventName, string payload)
    {
        if (payload.Length == 0)
            return false;

        if (string.IsNullOrEmpty(eventName) || string.Equals(eventName, "message", StringComparison.Ordinal))
            eventName = null;

        if (eventName is not null)
        {
            if (eventName == "availability")
            {
                if (payload != _availability)
                {
                    _availability = payload;
                    _log.Info($"实时区状态：{payload}");
                }
                RaiseAvailability(payload);
                return true;
            }
            if (eventName == "like")
            {
                RaiseLike(payload);
                return true;
            }
            if (eventName == "ai-thinking")
            {
                RaiseThinking(payload);
                return true;
            }
            if (eventName == "mute")
            {
                RaiseMute(payload);
                return true;
            }
            if (eventName == "remove")
            {
                RaiseRemove(payload);
                return true;
            }
            return false;
        }

        if (_paused && !payload.Contains("\"mention", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _skippedWhilePaused);
            return false;
        }

        if (!DanmakuMessage.TryParse(payload, out DanmakuMessage? message) || message is null)
        {
            _log.Warn("弹幕解析失败，已跳过（字段不认识或不是 JSON）");
            return false;
        }

        int count = Interlocked.Increment(ref _received);
        if (count == 1 || count % 10 == 0)
            _log.Info($"收到 {count} 条弹幕");

        try
        {
            Received?.Invoke(message);
        }
        catch (Exception error)
        {
            // 渲染侧的异常不能顺着读流线程抛，否则连接会被当成"网络错误"重连。
            _log.Error("弹幕投递失败", error);
        }
        return true;
    }

    /// <summary>
    /// 解析 ai-thinking 帧：<c>{ messageId, state: pending|done, activity: {...} }</c>。
    /// <c>activity</c> 对齐站点与 <c>dsh-go</c> 约定：支持 <c>waiting / skill / tool / thinking / writing / retry / compaction / approval / question / stopping</c>，
    /// 读取瞬时速度 <c>tps</c>（tokens/秒，0–400，兼容旧 <c>cps</c> 0–240）与可选档位 <c>level</c>（0–4）；
    /// 终态（<c>done / error / failed / cancelled / timeout / idle</c>）或 <c>phase == "idle"</c> 统一视为结束，防止卡在「思考中」。
    /// 缺字段或校验不过时 <see cref="DanmakuThinkingState.Activity"/> 为 null，阶段退回 thinking（对齐站点兼容规则）。
    /// </summary>
    private void RaiseThinking(string payload)
    {
        if (ThinkingChanged is not { } handler)
            return;

        DanmakuThinkingState? parsed = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            string id = root.TryGetProperty("messageId", out var idValue) && idValue.ValueKind == JsonValueKind.String
                ? idValue.GetString() ?? string.Empty
                : string.Empty;
            string state = root.TryGetProperty("state", out var stateValue) && stateValue.ValueKind == JsonValueKind.String
                ? (stateValue.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;
            if (id.Length == 0 || state is not ("pending" or "done" or "error" or "failed" or "cancelled" or "timeout" or "idle"))
                return;
            DanmakuActivitySnapshot? activity = ReadActivity(root);
            bool pending = state == "pending" && !string.Equals(activity?.Phase, "idle", StringComparison.Ordinal);
            string fallbackPhase = activity?.Phase
                ?? (root.TryGetProperty("phase", out var topPhase) && topPhase.ValueKind == JsonValueKind.String
                    ? DanmakuActivity.Normalize(topPhase.GetString())
                    : "thinking");
            if (pending && fallbackPhase == "idle")
                fallbackPhase = "thinking";
            // 无 activity 的兼容 pending 帧对齐站点 danmaku.js:506，默认走 thinking（思考中）而非 waiting。
            parsed = new DanmakuThinkingState(id, pending, fallbackPhase, pending ? activity : null,
                Volatile.Read(ref _serverClockOffsetMs));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            _log.Info($"ai-thinking 帧解析失败：{error.Message}");
            return;
        }

        try
        {
            handler(parsed);
        }
        catch (Exception error)
        {
            _log.Error("ai-thinking 投递失败", error);
        }
    }

    /// <summary>读出公开活动载荷；phase 不认识时返回 null，缺失时间戳按 0 补齐以避免丢弃写作/速度帧。</summary>
    internal static DanmakuActivitySnapshot? ReadActivity(JsonElement root)
    {
        if (!root.TryGetProperty("activity", out JsonElement activity) || activity.ValueKind != JsonValueKind.Object)
            return null;

        string phase = activity.TryGetProperty("phase", out JsonElement phaseValue) &&
                       phaseValue.ValueKind == JsonValueKind.String
            ? (phaseValue.GetString() ?? string.Empty).Trim().ToLowerInvariant()
            : string.Empty;
        if (!DanmakuActivity.IsKnownPhase(phase))
            return null;

        long turnStartedAt = 0;
        if (activity.TryGetProperty("turnStartedAt", out JsonElement turnValue) &&
            turnValue.ValueKind == JsonValueKind.Number &&
            turnValue.TryGetInt64(out long parsedTurn) && parsedTurn >= 0)
        {
            turnStartedAt = parsedTurn;
        }

        long phaseStartedAt = 0;
        if (activity.TryGetProperty("phaseStartedAt", out JsonElement phaseStartValue) &&
            phaseStartValue.ValueKind == JsonValueKind.Number &&
            phaseStartValue.TryGetInt64(out long parsedPhaseStart) && parsedPhaseStart >= 0)
        {
            phaseStartedAt = parsedPhaseStart;
        }

        if (turnStartedAt > 0 && phaseStartedAt > 0)
        {
            if (phaseStartedAt < turnStartedAt)
                phaseStartedAt = turnStartedAt;
            else if (phaseStartedAt - turnStartedAt > ThinkingTimeoutMs)
                phaseStartedAt = turnStartedAt;
        }

        bool rateLimited = phase == "retry" &&
                           activity.TryGetProperty("rateLimited", out JsonElement limitedValue) &&
                           limitedValue.ValueKind == JsonValueKind.True;

        double? tps = TryReadBoundedDouble(activity, "tps", 0, 400)
                      ?? TryReadBoundedDouble(activity, "instantSpeed", 0, 400);

        double? cps = TryReadBoundedDouble(activity, "cps", 0, 240);

        int? level = null;
        if (activity.TryGetProperty("level", out JsonElement levelValue) &&
            levelValue.ValueKind == JsonValueKind.Number &&
            levelValue.TryGetInt32(out int parsedLevel) && parsedLevel is >= 0 and <= 4)
        {
            level = parsedLevel;
        }

        bool firstThinking = phase == "thinking" &&
                             activity.TryGetProperty("firstThinking", out JsonElement firstValue) &&
                             firstValue.ValueKind == JsonValueKind.True;

        string toolName = string.Empty;
        if (phase == "tool" && activity.TryGetProperty("toolName", out JsonElement toolValue) &&
            toolValue.ValueKind == JsonValueKind.String)
        {
            string raw = (toolValue.GetString() ?? string.Empty).Trim();
            if (IsSafeToolIdentifier(raw))
                toolName = raw;
        }

        return new DanmakuActivitySnapshot(phase, turnStartedAt, phaseStartedAt, rateLimited, cps, firstThinking,
            toolName, tps, level);
    }

    private static double? TryReadBoundedDouble(JsonElement obj, string name, double min, double max)
    {
        if (obj.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out double parsed) && double.IsFinite(parsed) && parsed >= min && parsed <= max)
        {
            return parsed;
        }
        return null;
    }

    private static bool IsSafeToolIdentifier(string raw)
    {
        if (raw.Length is 0 or > 32)
            return false;
        if (!char.IsAsciiLetterOrDigit(raw[0]))
            return false;
        foreach (char c in raw)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return false;
        }
        return true;
    }
    /// <summary>
    /// 处理一帧 <c>event: mute</c>。判据逐条对照站点前端 <c>setMute()</c>（<c>assets/danmaku.js:3335-3351</c>）：
    /// <c>muted</c> 必须是布尔，<c>muted:true</c> 且 <c>expiresAt</c> 非 null 时必须能解析成时间，
    /// 已经过期的一帧按「没被禁言」处理；<c>source</c> 只有 <c>"community"</c> 一个取值。
    /// 负载里没有任何身份字段，日志只打状态本身。
    /// </summary>
    private void RaiseMute(string payload)
    {
        if (!DanmakuMuteState.TryParse(payload, out DanmakuMuteState state))
        {
            _log.Warn("禁言帧解析失败，已跳过（字段不认识或不是 JSON）");
            return;
        }

        _log.Info($"禁言状态：{state.Describe()}");

        // 浮层拿不到这个 Stream 实例（插件装配不在本次改动范围），所以同时投进全局中枢。
        DanmakuMuteHub.Publish(state);

        Action<DanmakuMuteState>? handler = MuteChanged;
        if (handler is null)
            return;
        try
        {
            handler(state);
        }
        catch (Exception error)
        {
            // 订阅方抛异常不能顺着读流线程走，否则会被当成网络错误触发重连。
            _log.Error("禁言状态投递失败", error);
        }
    }

    /// <summary>处理一帧 <c>event: like</c>：站点推的是 <c>{ id, count }</c>（范围 1..10000）。</summary>
    private void RaiseLike(string payload)
    {
        Action<DanmakuLikeCount>? handler = LikeReceived;
        if (handler is null)
            return;

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            string id = root.TryGetProperty("id", out JsonElement idValue) &&
                        idValue.ValueKind == JsonValueKind.String
                ? idValue.GetString() ?? string.Empty
                : string.Empty;
            if (id.Length == 0)
                return;

            if (!root.TryGetProperty("count", out JsonElement countValue) ||
                countValue.ValueKind != JsonValueKind.Number ||
                !countValue.TryGetInt32(out int parsed) ||
                parsed < 1 || parsed > 10_000)
                return;

            handler(new DanmakuLikeCount(id, parsed));
        }
        catch (JsonException)
        {
            _log.Warn("点赞帧解析失败，已跳过");
        }
        catch (Exception error)
        {
            // 订阅方抛异常不能顺着读流线程走，否则会被当成网络错误触发重连。
            _log.Error("点赞帧投递失败", error);
        }
    }

    /// <summary>处理一帧 <c>event: remove</c>：兼容 <c>{ id }</c> 与站点 <c>{ ids: [...] }</c> 两种形态。</summary>
    private void RaiseRemove(string payload)
    {
        Action<string>? handler = Removed;
        if (handler is null)
            return;

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            var ids = new List<string>();
            if (root.TryGetProperty("id", out JsonElement single) && single.ValueKind == JsonValueKind.String)
            {
                string id = single.GetString()?.Trim() ?? string.Empty;
                if (id.Length > 0)
                    ids.Add(id);
            }
            if (root.TryGetProperty("ids", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in array.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String)
                        continue;
                    string id = entry.GetString()?.Trim() ?? string.Empty;
                    if (id.Length > 0)
                        ids.Add(id);
                }
            }

            foreach (string id in ids)
            {
                try
                {
                    handler(id);
                }
                catch (Exception error)
                {
                    _log.Error("撤回帧投递失败", error);
                }
            }
        }
        catch (JsonException)
        {
            _log.Warn("撤回帧解析失败，已跳过");
        }
        catch (Exception error)
        {
            _log.Error("撤回帧处理失败", error);
        }
    }

    /// <summary>处理一帧 <c>event: availability</c>：<c>{ active: true|false }</c>。</summary>
    private void RaiseAvailability(string payload)
    {
        Action<bool>? handler = AvailabilityChanged;
        if (handler is null)
            return;

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            if (!root.TryGetProperty("active", out JsonElement activeValue) ||
                activeValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return;

            handler(activeValue.GetBoolean());
        }
        catch (JsonException)
        {
            _log.Warn("实时区状态帧解析失败，已跳过");
        }
        catch (Exception error)
        {
            _log.Error("实时区状态投递失败", error);
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? wakeup;
        bool unsubscribeNetwork;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Received = null;
            LikeReceived = null;
            ThinkingChanged = null;
            Removed = null;
            AvailabilityChanged = null;
            ConnectionChanged = null;
            MuteChanged = null;
            wakeup = _backoffWakeup;
            _backoffWakeup = null;
            unsubscribeNetwork = _networkSubscribed;
            _networkSubscribed = false;
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already torn down.
            }
        }
        if (unsubscribeNetwork)
        {
            try
            {
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            }
            catch (Exception error) when (error is NetworkInformationException or PlatformNotSupportedException)
            {
                _ = error;
            }
        }
        try { wakeup?.Cancel(); } catch (ObjectDisposedException) { }
        _network.Dispose();
        DanmakuMuteHub.Reset();
        _cts.Dispose();
    }
}

/// <summary>
/// 一条公开弹幕（SSE 帧、<c>/recent</c>、<c>/history</c>、发送回执都是同一个结构）。
///
/// 画得出来的字段放主构造参数：Id / Text / Nickname / Color / IsGuest。
/// 其余原样收下、不解读，交给动作层和 UI 自己决定要不要用：
/// <list type="bullet">
/// <item><see cref="Kind"/>：空 = 普通弹幕，<c>ai</c> = 哦鲸鲸的回复，<c>moderation</c> = 管理公告；</item>
/// <item><see cref="ReplyTo"/>：这条回复的是哪条（AI 回复靠它挂到你的问题上）；</item>
/// <item><see cref="Admin"/> / <see cref="Staff"/> / <see cref="Member"/> / <see cref="Sponsor"/>：身份标记；</item>
/// <item><see cref="RankTag"/> / <see cref="RankTags"/>：<b>装备的身份标签</b>（见 <see cref="VisibleRankTags"/>）；</item>
/// <item><see cref="Uid"/>：站点账号 id（哦鲸鲸固定 0，游客没有这个字段）；</item>
/// <item><see cref="Mentions"/> / <see cref="Likes"/> / <see cref="CreatedAt"/>：@ 关系、赞数、时间戳。</item>
/// </list>
///
/// <b>为什么保留而不是丢弃</b>：站点改一个字段我们最多少画一点装饰，但如果连"这是 AI 回复"
/// 都解析不出来，UI 就永远分不出它和普通弹幕。
/// </summary>
internal sealed record DanmakuMessage(
    string Id,
    string Text,
    string Nickname,
    string Color,
    bool IsGuest)
{
    private const int MaxTextLength = 200;
    private const int MaxNicknameLength = 24;
    private const int MaxMentions = 5;
    private const int MaxLinks = 3;
    private const int MaxCitations = 5;

    private const string AiKind = "ai";
    private const string ModerationKind = "moderation";
    private const string AiColor = "ai-blue";

    /// <summary>站点消息类型：空 = 普通弹幕，<c>ai</c> = 哦鲸鲸，<c>moderation</c> = 管理公告。</summary>
    internal string Kind { get; init; } = string.Empty;

    /// <summary>被回复那条的 id（<c>kind:"ai"</c> 的消息一定带它）。</summary>
    internal string ReplyTo { get; init; } = string.Empty;

    /// <summary>公开弹幕通常不含账号 id，缺省为 -1。哦鲸鲸固定 0。</summary>
    internal int Uid { get; init; } = -1;

    internal bool Admin { get; init; }

    /// <summary>staff 的值（<c>owner</c> / <c>admin</c> / <c>moderator</c>），不是标记时为空。</summary>
    internal string Staff { get; init; } = string.Empty;

    internal bool Member { get; init; }

    internal bool Sponsor { get; init; }
    internal bool Creator { get; init; }

    /// <summary>站点给了 <c>anonymous:true</c>（匿名镜像消息）：头行整个不建，也不挂徽章。</summary>
    internal bool Anonymous { get; init; }

    private const int MaxRankTags = 32;

    /// <summary>站点「这次不挂徽章」的哨兵值（<c>assets/danmaku-renderer.js:113</c>）。</summary>
    internal const string RankTagNone = "none";

    /// <summary>
    /// 这条弹幕<b>装备的那一个</b>身份标签（站点旧字段 <c>rankTag</c>）：六个徽章键之一，
    /// <see cref="RankTagNone"/> 表示「明确不挂」，空串表示站点没给这个字段（自动模式）。
    /// 站点只在 <c>member === true</c>、非匿名、非公告时下发（<c>assets/danmaku-renderer.js:96</c>）。
    /// </summary>
    internal string RankTag { get; init; } = string.Empty;

    /// <summary>
    /// 这条弹幕<b>装备的身份标签列表</b>（站点 <c>rankTags</c>，顺序就是显示顺序）：
    /// <c>null</c> = 站点没给这个字段（自动模式 → 退回 staff + sponsor）；
    /// 空列表 = 明确一个都不挂。站点 <c>member === true</c> 且非匿名、非公告时才认这个字段
    /// （<c>assets/danmaku-renderer.js:78-81</c>）。这<b>不是</b>"账号拥有的全部"：
    /// 站点把发送方选中的那几个原样回填到消息里（<c>api/_danmaku.js:889-923</c> 校验过授权）。
    /// </summary>
    internal IReadOnlyList<string>? RankTags { get; init; }

    /// <summary>
    /// 这条弹幕该挂哪些徽章，逐条对照站点 <c>visibleRankTags</c>（<c>assets/danmaku-renderer.js:111-116</c>）：
    /// <list type="number">
    /// <item>有 <c>rankTags</c> 数组 → <b>原样用它</b>（顺序也不动，站点就是这样画的）；</item>
    /// <item>否则 <c>rankTag === 'none'</c> → 空（明确不挂）；</item>
    /// <item>否则 <c>rankTag</c> 有值 → 就那一个；</item>
    /// <item>两个字段都没有 → <c>[staff, sponsor]</c>，staff 在前、共创在后（站点自己的自动档）。</item>
    /// </list>
    /// <para>AI 不在这里：站点是 <c>appendIdentity</c> 直接给「AI 纪委」并 return
    /// （<c>assets/danmaku-renderer.js:151-157</c>），由调用方先判 <see cref="IsAi"/>。</para>
    /// </summary>
    internal IReadOnlyList<string> VisibleRankTags
    {
        get
        {
            if (RankTags is { } tags)
                return tags;
            if (string.Equals(RankTag, RankTagNone, StringComparison.Ordinal))
                return [];
            if (RankTag.Length > 0)
                return [RankTag];

            // 站点 parseItem 的第 71 行：staff 只认 owner / admin / moderator，认不出但 admin 为真时算 admin。
            string staff = StaffKey;
            var result = new List<string>(3);
            if (staff.Length > 0) result.Add(staff);
            if (Creator && staff != "owner") result.Add("creator");
            if (Sponsor) result.Add("sponsor");
            return result;
        }
    }

    /// <summary>
    /// 站点认的 staff 键（<c>assets/danmaku-renderer.js:70-71</c>）：公告与 AI 一律<b>不算</b> staff
    /// （站点那两个分支是 <c>!isModeration &amp;&amp; !ai &amp;&amp; …</c>），
    /// 值不认识但 <see cref="Admin"/> 为真时算 <c>admin</c>，否则空。
    /// </summary>
    internal string StaffKey
    {
        get
        {
            if (IsModeration || IsAi)
                return string.Empty;
            string staff = Staff.Trim().ToLowerInvariant();
            if (staff is "owner" or "admin" or "moderator")
                return staff;
            return Admin ? "admin" : string.Empty;
        }
    }

    /// <summary>服务器给的赞数；没有这个字段就是 0。</summary>
    internal int Likes { get; init; }

    /// <summary>被 @ 的人的 uid（站点在消息里放的是 <c>{uid,name}</c> 对象，这里只留 uid）。</summary>
    internal bool MentionAll { get; init; }
    internal IReadOnlyList<long> Mentions { get; init; } = [];

    /// <summary>发布时间（ISO 8601 字符串，站点原样给的）。</summary>
    internal string CreatedAt { get; init; } = string.Empty;

    // The public feed omits member UIDs. Never group on a nickname or a guest placeholder alone.
    internal bool ContinuesHistoryOf(DanmakuMessage older)
    {
        if (Uid == 0 || Uid != older.Uid || IsGuest || older.IsGuest || Anonymous || older.Anonymous ||
            IsAi || older.IsAi || IsModeration || older.IsModeration ||
            Nickname != older.Nickname || Avatar != older.Avatar || Color != older.Color || GroupTag != older.GroupTag ||
            Member != older.Member || SponsorTagFollowColor != older.SponsorTagFollowColor ||
            (Uid < 0 && (!Member || Nickname.Length == 0 || Avatar.Length == 0 || StaffKey != older.StaffKey)) ||
            !VisibleRankTags.SequenceEqual(older.VisibleRankTags))
            return false;

        return DateTimeOffset.TryParse(older.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var before) &&
            DateTimeOffset.TryParse(CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var now) &&
            (now - before).TotalSeconds is >= 0 and <= 60;
    }

    /// <summary>成员头像哈希（32 位小写十六进制；非成员或无头像为空）。</summary>
    internal string Avatar { get; init; } = string.Empty;

    /// <summary>群号标签（1–8；0 = 无）。</summary>
    internal int GroupTag { get; init; }

    /// <summary>共创徽章是否跟随当前弹幕配色。</summary>
    internal bool SponsorTagFollowColor { get; init; }

    /// <summary>经站点审核通过的正文内可点击链接（最多 3 个，按偏移升序且不重叠）。</summary>
    internal IReadOnlyList<DanmakuLink> Links { get; init; } = [];

    /// <summary>AI 回答关联的站点页面键（如 <c>roadmap</c>、<c>config-check</c>）。</summary>
    internal string Page { get; init; } = string.Empty;

    /// <summary>AI 回答附带的引用来源（最多 5 个，仅校验通过的 <c>https://</c> 链接）。</summary>
    internal IReadOnlyList<DanmakuCitation> Citations { get; init; } = [];

    /// <summary>这是一条 AI 回复吗（宽松）：站点用 <c>kind:"ai"</c> 记号鲸鲸。</summary>
    internal bool IsAi => string.Equals(Kind, AiKind, StringComparison.Ordinal);

    /// <summary>这是一条管理公告吗。</summary>
    internal bool IsModeration => string.Equals(Kind, ModerationKind, StringComparison.Ordinal);

    /// <summary>
    /// 「这是哦鲸鲸在回复某条弹幕」的判定，逐条对照站点 <c>isBotReply()</c>：
    /// <c>kind === 'ai'</c> 且 <c>uid === 0</c> 且昵称是哦鲸鲸（简繁两体）且颜色 <c>ai-blue</c>
    /// 且 <c>replyTo</c> 是字符串。比只认 <see cref="IsAi"/> 严一格 —— 只认 kind 会把
    /// 「管理员伪造一个 kind:ai」也当成机器人，认全五个字段不会。
    /// </summary>
    internal bool IsAiReply =>
        IsAi && Uid == 0 && ReplyTo.Length > 0 &&
        string.Equals(Color, AiColor, StringComparison.Ordinal) &&
        (Nickname == "哦鲸鲸" || Nickname == "哦鯨鯨");

    /// <summary>
    /// 宽容解析：只认字符串 / 数字两种形态，正文缺失就整条丢掉（记日志由调用方做）。
    /// 身份与类型字段只做「认得出来就留」，认不出来就是默认值，绝不因此丢消息。
    /// </summary>
    internal static bool TryParse(string json, out DanmakuMessage? message)
    {
        message = null;
        if (json.Length is 0 or > 8192)
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            JsonElement root = document.RootElement;

            string rawText = ReadString(root, "text");
            string text = rawText.Trim();
            if (text.Length == 0)
                return false;
            if (text.Length > MaxTextLength)
                text = SafeTruncate(text, MaxTextLength);

            string nickname = ReadString(root, "nickname").Trim();
            if (nickname.Length > MaxNicknameLength)
                nickname = SafeTruncate(nickname, MaxNicknameLength);

            string id = ReadId(root);
            if (id.Length == 0)
                id = Guid.NewGuid().ToString("N");

            string kind = ReadString(root, "kind");
            bool member = ReadFlag(root, "member");
            bool admin = ReadFlag(root, "admin");
            // 站点的 staff 是**字符串角色**（owner / admin / moderator），不是布尔。
            // 以前先按布尔读，读成功就把角色吞成占位串 "staff"，颜色只能靠兜底。
            string staff = ReadString(root, "staff");
            if (staff.Length == 0 && ReadFlag(root, "staff"))
                staff = "staff";
            bool sponsor = ReadFlag(root, "sponsor");
            bool anonymous = ReadFlag(root, "anonymous");

            // 身份标签：站点只认 member、非匿名、非公告这三条同时成立时的 rankTag / rankTags
            // （assets/danmaku-renderer.js:96-97 的 gate ＋ api/_danmaku-history.js:39-45 的校验）。
            // 两个字段同时出现算无效（站点的 hasMixedRankTags），整对当没给 → 退回自动档。
            // 这里只"认得出来就留"：值不合法就是"站点没给"，绝不因此丢消息。
            string rankTag = string.Empty;
            IReadOnlyList<string>? rankTags = null;
            bool hasRankTag = root.TryGetProperty("rankTag", out JsonElement rankTagValue);
            bool hasRankTags = root.TryGetProperty("rankTags", out JsonElement rankTagsValue);
            if (member && !anonymous && kind.Length == 0 && !(hasRankTag && hasRankTags))
            {
                if (hasRankTags)
                    rankTags = ReadRankTagList(rankTagsValue);
                else if (hasRankTag && rankTagValue.ValueKind == JsonValueKind.String)
                {
                    string value = rankTagValue.GetString() ?? string.Empty;
                    if (IsRankTagId(value) || string.Equals(value, RankTagNone, StringComparison.Ordinal))
                        rankTag = value;
                }
            }

            // AI 回复和系统公告不是"游客"：把游客显示关掉时，它们不该跟着消失。
            bool isAi = string.Equals(kind, AiKind, StringComparison.Ordinal);
            bool isModeration = string.Equals(kind, ModerationKind, StringComparison.Ordinal);
            bool guest = !member && !admin && staff.Length == 0 && !sponsor && kind.Length == 0;

            string avatarRaw = ReadString(root, "avatar");
            string avatar = member && IsLowerHex(avatarRaw, 32) ? avatarRaw : string.Empty;

            int rawGroupTag = ReadInt(root, "groupTag", 0);
            int groupTag = !isModeration && !isAi && rawGroupTag is >= 1 and <= 8 ? rawGroupTag : 0;

            bool sponsorFollowFlag = ReadFlag(root, "sponsorTagFollowColor");
            bool sponsorTagActive = rankTags is not null
                ? rankTags.Contains("sponsor", StringComparer.Ordinal)
                : string.Equals(rankTag, "sponsor", StringComparison.Ordinal) || (rankTag.Length == 0 && sponsor);
            bool sponsorTagFollowColor = member && !anonymous && sponsorFollowFlag && sponsorTagActive;

            IReadOnlyList<DanmakuLink> links = kind.Length == 0 && string.Equals(text, rawText, StringComparison.Ordinal)
                ? ReadLinks(root, text)
                : [];

            string pageRaw = ReadString(root, "page");
            string page = isAi && IsValidPageKey(pageRaw) ? pageRaw : string.Empty;
            IReadOnlyList<DanmakuCitation> citations = isAi ? ReadCitations(root) : [];

            message = new DanmakuMessage(id, text, nickname, ReadString(root, "color"), IsGuest: guest)
            {
                Kind = kind,
                ReplyTo = ReadString(root, "replyTo"),
                Uid = ReadInt(root, "uid", -1),
                Admin = admin,
                Staff = staff,
                Member = member,
                Sponsor = sponsor,
                Creator = member && !anonymous && kind.Length == 0 && ReadFlag(root, "creator"),
                Anonymous = anonymous,
                RankTag = rankTag,
                RankTags = rankTags,
                Likes = ReadInt(root, "likes", 0),
                MentionAll = ReadFlag(root, "mentionAll") && kind.Length == 0,
                Mentions = ReadMentions(root),
                CreatedAt = ReadString(root, "createdAt"),
                Avatar = avatar,
                GroupTag = groupTag,
                SponsorTagFollowColor = sponsorTagFollowColor,
                Links = links,
                Page = page,
                Citations = citations,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadInt(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
            return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out int number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => fallback,
        };
    }

    /// <summary>@ 关系：站点发 <c>[{uid,name}]</c>，发送请求收 <c>[uid]</c>，两种都认。</summary>
    private static IReadOnlyList<long> ReadMentions(JsonElement root)
    {
        if (!root.TryGetProperty("mentions", out JsonElement value) || value.ValueKind != JsonValueKind.Array)
            return [];

        var uids = new List<long>();
        foreach (JsonElement entry in value.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Number && entry.TryGetInt64(out long plain))
                uids.Add(plain);
            else if (entry.ValueKind == JsonValueKind.Object &&
                     entry.TryGetProperty("uid", out JsonElement nested) &&
                     nested.ValueKind == JsonValueKind.Number && nested.TryGetInt64(out long uid))
                uids.Add(uid);

            if (uids.Count >= MaxMentions)
                break;
        }
        return uids;
    }

    /// <summary>
    /// <c>rankTags</c>：仅保留格式有效且不重复的展示 ID。新标签由宿主决定能否显示。
    /// （站点 <c>hasValidRankTags</c>，<c>api/_danmaku-history.js:39-42</c>）。
    /// 空数组是合法的「一个都不挂」；不合法就返回 <c>null</c>，等同于站点没给这个字段。
    /// </summary>
    private static IReadOnlyList<string>? ReadRankTagList(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
            return null;

        var keys = new List<string>();
        foreach (JsonElement entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
                return null;
            string key = entry.GetString() ?? string.Empty;
            if (!IsRankTagId(key) || keys.Contains(key, StringComparer.Ordinal))
                return null;
            keys.Add(key);
            if (keys.Count > MaxRankTags)
                return null;
        }
        return keys;
    }

    // Only a display key. It never changes Staff, Admin, Sponsor or Creator.
    internal static bool IsRankTagId(string value) => value is { Length: > 0 and <= 32 }
        && value is not ("ai" or "none" or "auto" or "staff" or "moderation")
        && char.IsAsciiLetterLower(value[0]) && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    internal static bool IsLowerHex(string value, int length)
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

    internal static bool IsValidPageKey(string value)
    {
        if (value.Length is 0 or > 32)
            return false;
        if (value[0] is not (>= 'a' and <= 'z'))
            return false;
        for (int index = 1; index < value.Length; index++)
        {
            char c = value[index];
            if (c is not ((>= 'a' and <= 'z') or '.' or '-'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 安全解析正文内的可点击链接（对照 <c>assets/danmaku-renderer.js:180-198</c> 的 <c>safeLinks</c>）：
    /// 最多 3 条、非重叠、索引在正文范围内、仅允许无凭据的 http/https，且正文片段与目标 URL 一致。
    /// 任一项不合法就整组丢弃（fail-closed）。
    /// </summary>
    private static IReadOnlyList<DanmakuLink> ReadLinks(JsonElement root, string text)
    {
        if (!root.TryGetProperty("links", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
            return [];

        var links = new List<DanmakuLink>(MaxLinks);
        int prevEnd = 0;
        foreach (JsonElement entry in array.EnumerateArray())
        {
            if (links.Count >= MaxLinks || entry.ValueKind != JsonValueKind.Object)
                return [];

            if (!entry.TryGetProperty("start", out JsonElement startEl) || startEl.ValueKind != JsonValueKind.Number ||
                !startEl.TryGetInt32(out int start) ||
                !entry.TryGetProperty("end", out JsonElement endEl) || endEl.ValueKind != JsonValueKind.Number ||
                !endEl.TryGetInt32(out int end))
                return [];

            if (start < prevEnd || end <= start || end > text.Length)
                return [];

            string urlRaw = ReadString(entry, "url");
            if (urlRaw.Length == 0 || urlRaw.Length > 1024)
                return [];

            string label = text[start..end];
            if (!IsCleanLinkLabel(label))
                return [];

            if (!Uri.TryCreate(urlRaw, UriKind.Absolute, out Uri? url) ||
                (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(url.UserInfo))
                return [];

            string labelCandidate = label.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                    label.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? label
                : "https://" + label;
            if (!Uri.TryCreate(labelCandidate, UriKind.Absolute, out Uri? labelUri) ||
                Uri.Compare(url, labelUri,
                    UriComponents.SchemeAndServer | UriComponents.PathAndQuery | UriComponents.Fragment,
                    UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
                return [];

            links.Add(new DanmakuLink(start, end, url.AbsoluteUri));
            prevEnd = end;
        }
        return links;
    }

    private static bool IsCleanLinkLabel(string label)
    {
        foreach (char c in label)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\' ||
                CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                return false;
        }
        return label.Length > 0;
    }

    /// <summary>
    /// 安全解析 AI 引用来源（最多 5 条）：支持 <c>{ url, label? }</c>（仅合法 <c>https://</c>）与
    /// <c>{ page }</c>（映射到站点页面键）。
    /// </summary>
    private static IReadOnlyList<DanmakuCitation> ReadCitations(JsonElement root)
    {
        if (!root.TryGetProperty("citations", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
            return [];

        var citations = new List<DanmakuCitation>(MaxCitations);
        foreach (JsonElement entry in array.EnumerateArray())
        {
            if (citations.Count >= MaxCitations)
                break;
            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            string pageKey = ReadString(entry, "page");
            if (pageKey.Length > 0)
            {
                if (IsValidPageKey(pageKey) && DanmakuAnswerLinks.IsKnownPageKey(pageKey))
                    citations.Add(new DanmakuCitation(string.Empty, string.Empty, pageKey));
                continue;
            }

            string urlRaw = ReadString(entry, "url").Trim();
            if (urlRaw.Length is 0 or > 1024 || ContainsInvalidUrlChars(urlRaw))
                continue;
            if (!Uri.TryCreate(urlRaw, UriKind.Absolute, out Uri? uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                uri.Host.Length == 0)
                continue;

            string label = ReadString(entry, "label").Trim();
            if (label.Length == 0)
            {
                label = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                    ? uri.Host[4..]
                    : uri.Host;
            }
            else if (label.Length > 32)
            {
                label = label[..32];
            }

            citations.Add(new DanmakuCitation(label, uri.AbsoluteUri));
        }
        return citations;
    }

    private static bool ContainsInvalidUrlChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '<' or '>' or '"' or '`' ||
                CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                return true;
        }
        return false;
    }

    private static string SafeTruncate(string value, int maxChars)
    {
        if (value.Length <= maxChars)
            return value;
        int end = maxChars;
        if (end > 0 && char.IsHighSurrogate(value[end - 1]))
            end--;
        return value[..end];
    }

    private static bool ReadFlag(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
            return false;
        return value.ValueKind == JsonValueKind.True;
    }

    private static string ReadId(JsonElement root)
    {
        if (!root.TryGetProperty("id", out JsonElement value))
            return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };
    }

    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "{0}（{1}）", Text,
            IsAiReply ? "AI 回复" : IsGuest ? "游客" : "成员");
}

/// <summary>正文内经审核通过的可点击链接区间（UTF-16 字符偏移）。</summary>
internal sealed record DanmakuLink(int Start, int End, string Url);

/// <summary>AI 回答附带的外部/站内引用条目。<see cref="PageKey"/> 非空时在渲染阶段按当前域名与语言动态解析。</summary>
internal sealed record DanmakuCitation(string Label, string Url, string PageKey = "");

/// <summary>
/// 站点 <c>assets/danmaku-answer-links.js</c> 的页面键映射，供 AI 回答底部链接药丸使用。
/// </summary>
internal static class DanmakuAnswerLinks
{
    private const string DefaultOrigin = "https://vi.ramirinko.top";

    private static readonly Dictionary<string, (string Href, string ZhCn, string ZhHant, string En, string Ja)> Pages =
        new(StringComparer.Ordinal)
        {
            ["home"] = ("/", "首页", "首頁", "Home", "ホーム"),
            ["roadmap"] = ("/#gameplay-progress", "移植进度", "移植進度", "Progress", "移植進捗"),
            ["news"] = ("/#timeline", "新闻时间线", "新聞時間線", "Timeline", "ニュース"),
            ["repos"] = ("/#dashboard", "工程档案", "工程檔案", "Archive", "開発記録"),
            ["repo.cgbj"] = ("/#dashboard", "工程档案", "工程檔案", "Archive", "開発記録"),
            ["config-check"] = ("/can-i-run/", "配置预估", "配置預估", "PC Check", "動作目安"),
            ["about"] = ("/about/", "关于本站", "關於本站", "About", "サイト情報"),
            ["about.faq"] = ("/about/#faq", "常见问题与星探说明", "常見問題與星探說明", "FAQ & Star-Scout", "よくある質問・星探"),
            ["login"] = ("https://account.ramirinko.top/", "登录", "登錄", "Sign in", "ログイン"),
            ["register"] = ("https://account.ramirinko.top/", "注册", "註冊", "Register", "アカウント作成"),
            ["groups"] = ("/#qqMenu", "QQ 交流群", "QQ 交流群", "QQ Groups", "QQ グループ"),
            ["credits"] = ("/thanks/", "鸣谢", "鳴謝", "Credits", "謝辞"),
            ["downloads"] = ("/#downloads", "下载区", "下載區", "Downloads", "ダウンロード"),
            ["download-catalog"] = ("/download/", "文件下载", "檔案下載", "File Downloads", "ファイルダウンロード"),
            ["countdown"] = ("/#community-event", "社区倒计时", "社群倒數計時", "Community Countdown", "コミュニティのカウントダウン"),
            ["traffic"] = ("/#trafficBoard", "访问统计", "瀏覽統計", "Site Traffic", "アクセス統計"),
            ["music"] = ("/#musicToggle", "音乐播放器", "音樂播放器", "Music Player", "音楽プレーヤー"),
            ["maintenance"] = ("/api/site-maintenance", "公开维护资料", "公開維護資料", "Public maintenance notes", "公開メンテナンス資料"),
            ["component.menu"] = ("/#siteMenu", "打开网站菜单", "開啟網站選單", "Open site menu", "メニューを開く"),
            ["component.live-chat"] = ("/#danmakuToggle", "打开实时弹幕", "開啟即時彈幕", "Open live danmaku", "弾幕を開く"),
            ["component.chat-history"] = ("/#danmakuHistoryToggle", "打开历史弹幕", "開啟歷史彈幕", "Open danmaku history", "弾幕履歴を開く"),
            ["component.style"] = ("/#danmakuOptions", "打开弹幕样式", "開啟彈幕樣式", "Open danmaku style", "弾幕の表示設定を開く"),
            ["component.scoring"] = ("/#portScoreDialog", "查看评分规则", "查看評分規則", "See scoring rules", "評価基準を見る"),
            ["component.hardware-form"] = ("/can-i-run/#hardwareConfigTitle", "选择电脑配置", "選擇電腦配置", "Select hardware", "構成を選択"),
            ["component.hardware-targets"] = ("/can-i-run/#hardwareTargets", "查看目标配置表", "查看目標配置表", "View target table", "目標別の基準値を見る"),
            ["component.hardware-results"] = ("/can-i-run/#hardwareResults", "查看对照结果", "查看對照結果", "View comparison results", "比較結果を見る"),
            ["component.evidence"] = ("/about/#evidence", "查看证据说明", "查看證據說明", "Read evidence guide", "根拠の説明を見る"),
            ["component.sources"] = ("/about/#sources", "查看公开来源", "查看公開來源", "See public sources", "公開情報源を見る"),
            ["component.feedback-form"] = ("/feedback/#feedbackForm", "前往反馈表单", "前往反饋表單", "Open feedback form", "フィードバックフォームへ"),
            ["component.obs-progress"] = ("/obs/#obsConfigProgress", "配置移植进度", "配置移植進度", "Set up OBS progress", "OBS の移植進捗を設定"),
            ["component.obs-timeline"] = ("/obs/#obsConfigTimeline", "配置新闻时间线", "配置新聞時間線", "Set up OBS timeline", "OBS のタイムラインを設定"),
            ["component.obs-archive"] = ("/obs/#obsConfigArchive", "配置工程档案", "配置工程檔案", "Set up OBS archive", "OBS の開発記録を設定"),
            ["component.obs-danmaku"] = ("/obs/#obsConfigDanmaku", "配置实时弹幕", "配置即時彈幕", "Set up OBS danmaku", "OBS の弾幕を設定"),
            ["component.obs-online"] = ("/obs/#obsConfigOnline", "配置在线人数", "配置線上人數", "Set up OBS online count", "OBS のオンライン人数を設定"),
            ["obs"] = ("/obs/", "OBS 配置", "OBS 配置", "OBS Setup", "OBS 設定"),
            ["rss"] = ("/rss.xml", "RSS 订阅", "RSS 訂閱", "RSS Feed", "RSS 購読"),
            ["feedback"] = ("/feedback/", "反馈建议", "反饋建議", "Feedback", "フィードバック"),
            ["mirror"] = ("https://vix.ramirinko.top/", "备用站", "備用站", "Mirror Site", "ミラーサイト"),
            ["announcements"] = ("/#announcements", "站公告", "站公告", "Site Notices", "サイト告知"),
            ["stats"] = ("/stats/", "星探大数据", "星探大數據", "Star-Scout Stats", "星探統計"),
            ["stats.perf"] = ("/stats/#statsPerfSection", "仓库与构建性能表现", "倉庫與構建性能表現", "Repo & Build FPS", "リポジトリ・ビルド別 FPS"),
            ["stats.online"] = ("/stats/#statsOnlineSection", "实时在线来源与版本分布", "實時在線來源與版本分佈", "Live Online Breakdown", "オンライン内訳"),
            ["stats.hardware"] = ("/stats/#statsHardwareSection", "硬件配置分布", "硬體配置分佈", "Hardware Distribution", "ハードウェア分布"),
            ["stats.crashes"] = ("/stats/#statsCrashesSection", "常见退出码与崩溃聚类", "常見退出碼與崩潰聚類", "Crash Clusters", "クラッシュ集計"),
            ["workshop"] = ("/workshop/", "创意工坊", "創意工坊", "Workshop", "ワークショップ"),
            ["workshop-docs"] = ("/workshop/docs/", "工坊编写文档", "工坊編寫文檔", "Workshop Docs", "ワークショップ開発ガイド"),
            ["changelog"] = ("/changelog/", "更新日志", "更新日誌", "Changelog", "更新履歴"),
        };

    internal static bool IsKnownPageKey(string? pageKey) =>
        !string.IsNullOrEmpty(pageKey) && Pages.ContainsKey(pageKey);

    internal static bool TryResolvePage(string pageKey, string? origin, string? language,
        out string label, out string url)
    {
        label = string.Empty;
        url = string.Empty;
        if (string.IsNullOrEmpty(pageKey) || !Pages.TryGetValue(pageKey, out var entry))
            return false;

        string lang = NormalizeLocale(language);
        if (string.Equals(pageKey, "downloads", StringComparison.Ordinal) &&
            string.Equals(lang, "en", StringComparison.Ordinal))
        {
            return false;
        }

        label = lang switch
        {
            "zh-Hant" => entry.ZhHant,
            "en" => entry.En,
            "ja" => entry.Ja,
            _ => entry.ZhCn,
        };

        if (entry.Href.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = entry.Href;
            return true;
        }

        string baseOrigin = string.IsNullOrWhiteSpace(origin) ? DefaultOrigin : origin.TrimEnd('/');
        int hashIndex = entry.Href.IndexOf('#');
        string path = hashIndex >= 0 ? entry.Href[..hashIndex] : entry.Href;
        string fragment = hashIndex >= 0 ? entry.Href[hashIndex..] : string.Empty;
        url = $"{baseOrigin}{path}?lang={lang}{fragment}";
        return true;
    }

    private static string NormalizeLocale(string? language)
    {
        string code = (language ?? string.Empty).Trim().ToLowerInvariant();
        if (code.StartsWith("zh-hant", StringComparison.Ordinal) || code is "zh-tw" or "zh-hk" or "zh-mo")
            return "zh-Hant";
        if (code.StartsWith("en", StringComparison.Ordinal))
            return "en";
        if (code.StartsWith("ja", StringComparison.Ordinal))
            return "ja";
        return "zh-CN";
    }
}

/// <summary>
/// 一帧 <c>event: like</c>：哪条弹幕、当前赞数。站点只广播"变大了的那个值"，
/// 调用方自己决定要不要接受（站点前端的规则是：比本地大才接受）。
/// </summary>
internal sealed record DanmakuLikeCount(string MessageId, int Count);

/// <summary>
/// 一帧 <c>ai-thinking</c> 的公开活动载荷（字段与校验对齐站点及 <c>dsh-go</c> 瞬时思考速度协议）。
/// 时间都是 epoch 毫秒；<see cref="Tps"/> 为瞬时 tokens/秒（0–400，主通道，兼容旧 <see cref="Cps"/> 0–240），
/// <see cref="Level"/> 为可选服务端迟滞档位（0–4）；<see cref="RateLimited"/> 只在 <c>retry</c>、
/// <see cref="FirstThinking"/> 只在 <c>thinking</c>、<see cref="ToolName"/> 只在 <c>tool</c> 时保留。
/// </summary>
internal sealed record DanmakuActivitySnapshot(
    string Phase,
    long TurnStartedAt,
    long PhaseStartedAt,
    bool RateLimited,
    double? Cps,
    bool FirstThinking,
    string ToolName,
    double? Tps = null,
    int? Level = null);

/// <summary>
/// 一条「哦鲸鲸正在想」的状态：pending=开始、done=结束，phase 是公开相位之一。
/// <see cref="Activity"/> 为 null 表示这一帧没带活动载荷（兼容模式），界面按站点规则退回 <c>thinking</c> 并用本地起算时间计时。
/// </summary>
internal sealed record DanmakuThinkingState(
    string MessageId,
    bool Pending,
    string Phase,
    DanmakuActivitySnapshot? Activity = null,
    long ServerClockOffsetMs = 0);

/// <summary>
/// 站点下发的禁言状态，就是 <c>event: mute</c> 那一帧的负载。
///
/// <para><b>真实形状</b>（<c>api/_danmaku.js:1523-1530、1335-1342、1576</c>）：
/// <c>{ "muted": true|false, "expiresAt": "ISO 时间"|null, "source": "community"(可选) }</c>。
/// 没有 <c>reason</c>、没有对象 id —— 被禁的是谁？这一帧本来就是「发给被禁的那个人」的，
/// 所以只有状态。永久封禁是 <c>expiresAt:null</c>，社区投票禁言额外带 <c>source:"community"</c>。</para>
/// </summary>
internal sealed record DanmakuMuteState(bool Muted, DateTimeOffset? ExpiresAt, bool Community)
{
    /// <summary>「没被禁言」：初始值，也是解禁帧归一化之后的样子。</summary>
    internal static readonly DanmakuMuteState Clean = new(false, null, false);

    /// <summary>没有到期时间 = 站点说的永久封禁（<c>expiresAt:null</c>）。</summary>
    internal bool Permanent => Muted && ExpiresAt is null;

    /// <summary>日志用的一句话。不含令牌、账号、设备标识（站点这一帧里也没有这些）。</summary>
    internal string Describe() => !Muted
        ? "可以发送"
        : Permanent
            ? Community ? "社区禁言（无到期时间）" : "禁言（无到期时间）"
            : string.Format(CultureInfo.InvariantCulture, "{0}至 {1:yyyy-MM-dd HH:mm}",
                Community ? "社区禁言 " : "禁言 ", ExpiresAt!.Value.ToLocalTime());

    /// <summary>
    /// 宽容解析，判据照抄站点 <c>setMute()</c>（<c>assets/danmaku.js:3335-3341</c>）：
    /// <c>muted</c> 必须是布尔；<c>muted:true</c> 且带到期时间时必须能解析，过期帧算解禁。
    /// </summary>
    internal static bool TryParse(string json, out DanmakuMuteState state)
    {
        state = Clean;
        if (json.Length is 0 or > 512)
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (!root.TryGetProperty("muted", out JsonElement mutedValue) ||
                mutedValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            bool muted = mutedValue.GetBoolean();
            string expiresAt = root.TryGetProperty("expiresAt", out JsonElement expiryValue) &&
                               expiryValue.ValueKind == JsonValueKind.String
                ? expiryValue.GetString() ?? string.Empty
                : string.Empty;

            DateTimeOffset? until = null;
            if (expiresAt.Length > 0)
            {
                if (!TryParseTimestamp(expiresAt, out DateTimeOffset deadline))
                    return false;
                until = deadline;
            }

            // 断线重放 / 计时器晚到的一帧：时间已经过去，就当解禁。
            if (muted && until is { } expired && expired <= DateTimeOffset.Now)
            {
                state = Clean;
                return true;
            }

            bool community = muted && until is not null &&
                             root.TryGetProperty("source", out JsonElement source) &&
                             source.ValueKind == JsonValueKind.String &&
                             string.Equals(source.GetString(), "community", StringComparison.Ordinal);

            state = new DanmakuMuteState(muted, muted ? until : null, community);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>站点的时间戳都是 <c>toISOString()</c> 出来的；顺带认不带偏移的写法。</summary>
    internal static bool TryParseTimestamp(string value, out DateTimeOffset parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out parsed);
    }
}

/// <summary>
/// 禁言状态的全局中枢：<see cref="DanmakuStream"/> 收到 <c>event: mute</c> 就往这里投一份，
/// <see cref="DanmakuOverlay"/> 订阅它来算输入框能不能用。
///
/// <para><b>为什么是 static</b>：本插件里 Stream 由 <c>DanmakuPlugin</c> 创建、浮层由它另外创建，
/// 两者之间没有互相引用（那个装配文件不在本次改动范围）。中枢只做「最后一次状态 + 订阅者」，
/// 不持有网络、不持有 UI，也不缓存任何身份信息。订阅方断开时必须把返回的句柄 Dispose 掉，
/// 否则插件重载后旧浮层会被幽灵调用。</para>
/// </summary>
internal static class DanmakuMuteHub
{
    private static readonly object Sync = new();
    private static readonly List<Action<DanmakuMuteState>> Sinks = [];
    private static DanmakuMuteState _current = DanmakuMuteState.Clean;

    /// <summary>当前已知状态（没收到过任何帧就是「没被禁言」）。</summary>
    internal static DanmakuMuteState Current
    {
        get
        {
            lock (Sync)
            {
                if (_current.Muted && _current.ExpiresAt is { } expires && expires <= DateTimeOffset.Now)
                    _current = DanmakuMuteState.Clean;
                return _current;
            }
        }
    }

    /// <summary>重连或插件销毁时清空静态缓存，避免旧连接/旧账号的禁言状态残留。</summary>
    internal static void Reset()
    {
        lock (Sync)
            _current = DanmakuMuteState.Clean;
    }

    /// <summary>
    /// 订阅，并<b>立刻</b>拿到当前状态一次（晚挂上的浮层也能马上禁用输入框）。
    /// 返回的句柄 Dispose 时退订。
    /// </summary>
    internal static IDisposable Observe(Action<DanmakuMuteState> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);

        DanmakuMuteState snapshot;
        lock (Sync)
        {
            Sinks.Add(sink);
            snapshot = _current;
        }

        try
        {
            sink(snapshot);
        }
        catch (Exception)
        {
            // 订阅方自己炸不该挡住别人（也不能让读流线程看见异常）。
        }

        return new Subscription(sink);
    }

    /// <summary>投递一帧状态。读流线程调用，订阅方负责切线程。</summary>
    internal static void Publish(DanmakuMuteState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        Action<DanmakuMuteState>[] sinks;
        lock (Sync)
        {
            _current = state;
            sinks = [.. Sinks];
        }

        foreach (Action<DanmakuMuteState> sink in sinks)
        {
            try
            {
                sink(state);
            }
            catch (Exception)
            {
                // 同上：一个订阅者坏掉不影响其它订阅者。
            }
        }
    }

    private sealed class Subscription(Action<DanmakuMuteState> sink) : IDisposable
    {
        private Action<DanmakuMuteState>? _sink = sink;

        public void Dispose()
        {
            Action<DanmakuMuteState>? target = Interlocked.Exchange(ref _sink, null);
            if (target is null)
                return;
            lock (Sync)
                Sinks.Remove(target);
        }
    }
}
