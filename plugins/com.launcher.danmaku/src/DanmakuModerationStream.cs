using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 人工复核的实时订阅（WP3）。
///
/// <para><b>什么时候跑：</b>只有 <c>IsSignedIn &amp;&amp; CanModerate</c> 时才启动。登出、降权、
/// 收到 401/403 立刻取消 <see cref="CancellationTokenSource"/> 并回到 <see cref="DanmakuModerationStreamMode.Idle"/>，
/// 由调用方（<see cref="DanmakuOverlay"/>）同时清掉本地复核缓存。</para>
///
/// <para><b>两条腿：</b></para>
/// <list type="number">
/// <item><b>SSE</b>：<c>GET /api/launcher/danmaku/admin/events</c>，Bearer 鉴权，按行解析，
///       只认 <c>event: ready</c>（连上了）与 <c>event: word-review</c>（一条复核的增删改）。</item>
/// <item><b>轮询</b>：服务端没部署（404/405）或连续断线三次 → 每 20 秒
///       <c>ListWordReviewsAsync("pending", 30)</c>；窗口最小化 / 非前台时降到 60 秒。</item>
/// </list>
///
/// <para><b>为什么不像公共弹幕流那样一直重连：</b>待复核数据是审核材料，连不上就该安静地退一步，
/// 而不是每隔两秒敲一次服务端。</para>
/// </summary>
internal sealed class DanmakuModerationStream : IDisposable
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(6),
        TimeSpan.FromSeconds(12),
        TimeSpan.FromSeconds(30),
    ];

    /// <summary>服务端每 15 秒发一次 <c>: keepalive</c>；45 秒收不到任何字节就自己断开重连。</summary>
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(45);

    /// <summary>窗口在前台时的轮询间隔。</summary>
    private static readonly TimeSpan PollActive = TimeSpan.FromSeconds(20);

    /// <summary>窗口最小化 / 非前台时的轮询间隔（省电省流量）。</summary>
    private static readonly TimeSpan PollQuiet = TimeSpan.FromSeconds(60);

    /// <summary>连续这么多次连不上就降级成轮询。</summary>
    private const int DegradeAfterFailures = 3;

    private const int MaxFrameDataChars = 65_536;

    /// <summary>轮询一次要多少条：一页 30 条足够覆盖「刚冒出来的几条」。</summary>
    private const int PollLimit = 30;

    private readonly DanmakuActions _actions;
    private readonly IPluginAccount? _account;
    private readonly IPluginLog _log;
    private readonly Func<bool> _quiet;
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private Task _loop = Task.CompletedTask;
    private readonly Func<Action, bool> _post;
    private volatile ModerationConnection? _connection;
    private volatile bool _disposed;

    internal DanmakuModerationStream(DanmakuActions actions, IPluginAccount? account, IPluginLog log, Func<bool> quiet, Func<Action, bool> post)
    {
        _post = post;
        _actions = actions;
        _account = account;
        _log = log;
        _quiet = quiet;
    }

    /// <summary>一条复核事件（SSE 推送：新到的 pending，或别处决断后的状态变更）。在后台线程上触发。</summary>
    internal event Action<DanmakuWordReview>? ReviewArrived;
    internal event Action<IReadOnlyList<DanmakuReceipt>>? ReceiptsArrived;

    /// <summary>一次轮询的完整快照（已经去重成 pending 队列）。在后台线程上触发。</summary>
    internal event Action<IReadOnlyList<DanmakuWordReview>>? QueuePolled;

    /// <summary>订阅方式变了（连上 / 降级 / 停止）。在后台线程上触发。</summary>
    internal event Action<DanmakuModerationStreamMode>? ModeChanged;

    internal DanmakuModerationStreamMode Mode => _connection?.Mode ?? DanmakuModerationStreamMode.Idle;

    internal bool IsRunning
    {
        get
        {
            lock (_gate)
                return _cts is not null;
        }
    }

    /// <summary>启动（已经在跑就什么都不做）。前提由调用方保证：已登录且 <see cref="DanmakuActions.CanModerate"/>。</summary>
    internal void Start()
    {
        lock (_gate)
        {
            if (_disposed || _cts is not null)
                return;
            var connection = _connection = new ModerationConnection();
            var cts = new CancellationTokenSource();
            _cts = cts;
            try
            {
                _loop = Task.Run(() => RunAsync(cts, connection), CancellationToken.None);
            }
            catch (Exception error) when (error is InvalidOperationException or TaskCanceledException)
            {
                _cts = null;
                _connection = null;
                cts.Dispose();
                _ = error;
                return;
            }
        }
        _log.Info("人工复核实时订阅：已启动（优先 SSE）");
    }

    /// <summary>
    /// 停掉（幂等）。取消 <see cref="CancellationTokenSource"/>，在途请求会一起收掉。
    /// 等循环和取消回调结束后释放令牌源。
    /// </summary>
    internal void Stop(string reason = "")
    {
        CancellationTokenSource? cts;
        Task loop;
        lock (_gate)
        {
            cts = _cts;
            loop = _loop;
            _cts = null;
            _connection = null;
        }
        if (cts is null)
            return;
        _ = DanmakuCancellation.StopAsync(cts, loop);
        PublishIdle();
        _log.Info(reason.Length > 0 ? $"人工复核实时订阅：已停止（{reason}）" : "人工复核实时订阅：已停止");
    }

    private async Task RunAsync(CancellationTokenSource cts, ModerationConnection connection)
    {
        CancellationToken lifetime = cts.Token;
        int attempt = 0;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                if (_disposed || !_actions.IsSignedIn || !_actions.CanModerate)
                    break;

                var session = await _actions.Network.WaitAsync(lifetime).ConfigureAwait(false);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session);
                var token = linked.Token;
                if (connection.Degraded)
                {
                    try { await PollLoopAsync(connection, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (session.IsCancellationRequested) { }
                    if (!session.IsCancellationRequested) break;
                    connection.Degraded = false;
                    connection.Failures = attempt = 0;
                    SetMode(connection, DanmakuModerationStreamMode.Idle);
                    continue;
                }

                SetMode(connection, DanmakuModerationStreamMode.Connecting);
                bool gotData = false;
                try
                {
                    gotData = await ReadOnceAsync(connection, token).ConfigureAwait(false);
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    // Explicit offline cancels the stream, not the widget's lifetime.
                }
                catch (Exception error)
                {
                    _log.Warn($"人工复核订阅中断：{error.GetType().Name} — {error.Message}");
                }

                if (token.IsCancellationRequested)
                {
                    connection.Failures = attempt = 0;
                    SetMode(connection, DanmakuModerationStreamMode.Idle);
                    continue;
                }

                if (gotData)
                {
                    attempt = 0;
                }
                else if (++connection.Failures >= DegradeAfterFailures)
                {
                    Degrade(connection, $"连续 {connection.Failures} 次没连上");
                    continue;
                }

                TimeSpan delay = Backoff[Math.Min(attempt, Backoff.Length - 1)];
                attempt = Math.Min(attempt + 1, Backoff.Length - 1);
                try
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    connection.Failures = attempt = 0;
                    SetMode(connection, DanmakuModerationStreamMode.Idle);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止（登出 / 降权 / 插件关闭）。
        }
        finally
        {
            // 循环自己结束（降级后接口未开放、权限收回）时把 CTS 交还，
            // 下一次 SyncModerationStream 才能重新 Start —— 否则会一直显示「运行中」却什么也不做。
            bool completed;
            lock (_gate)
            {
                completed = ReferenceEquals(_cts, cts);
                if (completed) { _cts = null; _connection = null; }
            }
            if (completed)
            {
                cts.Dispose();
                PublishIdle();
            }
        }
    }

    /// <summary>连一次 SSE、读到断为止。返回值表示这一轮有没有真的接到数据（心跳也算）。</summary>
    private async Task<bool> ReadOnceAsync(ModerationConnection connection, CancellationToken token)
    {
        HttpClient? client = _account?.CreateAuthorizedClient();
        if (client is null)
        {
            // 未登录 / 令牌不可用：没有 Bearer 就连不上这条只有管理员能连的流。
            Degrade(connection, "拿不到带账号身份的客户端");
            return false;
        }

        string url = $"{_actions.ConsoleOrigin}/api/launcher/danmaku/admin/events";
        using HttpClient owned = client;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        using HttpResponseMessage response = await owned
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);

        if (token.IsCancellationRequested || _connection != connection) return false;
        int status = (int)response.StatusCode;
        if (status is 404 or 405)
        {
            Degrade(connection, $"服务端没有管理实时接口（HTTP {status}）");
            return false;
        }
        if (status == 401 || status == 403)
        {
            _actions.InvalidateModeration($"管理实时订阅被拒（HTTP {status}）");
            SetMode(connection, DanmakuModerationStreamMode.Idle);
            return false;
        }
        if (status == 429)
        {
            TimeSpan wait = response.Headers.RetryAfter?.Delta ?? PollQuiet;
            _log.Info($"管理实时订阅被限流（429）：{(int)wait.TotalSeconds} 秒后再试");
            try
            {
                await Task.Delay(wait, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            return true;   // 限流不是「连不上」：别计入降级次数。
        }
        if (!response.IsSuccessStatusCode)
        {
            _log.Warn($"管理实时订阅握手失败：HTTP {status} {response.ReasonPhrase}");
            return false;
        }

        _log.Info($"已连接人工复核实时订阅：{url} · HTTP {status}");

        using Stream body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: false);

        var data = new StringBuilder();
        bool hasData = false;
        bool frameOversized = false;
        string? eventName = null;
        bool gotData = false;
        bool firstLine = true;

        while (!token.IsCancellationRequested)
        {
            idleCts.CancelAfter(ReadIdleTimeout);
            string? line;
            try
            {
                line = await reader.ReadLineAsync(idleCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                _log.Warn($"管理实时订阅 {ReadIdleTimeout.TotalSeconds:0} 秒没有数据或心跳，主动重连");
                break;
            }
            if (line is null)
            {
                _log.Info("管理实时订阅被服务端关闭");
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
                    switch (eventName)
                    {
                        case "word-review":
                            DispatchWordReview(connection, data.ToString());
                            gotData = true;
                            break;
                        case "receipt":
                            if (!token.IsCancellationRequested && DanmakuReceipt.Parse(data.ToString()) is { Count: > 0 } items)
                                Publish(connection, ReceiptsArrived, items);
                            gotData = true;
                            break;
                        case "ready":
                            gotData = true;
                            connection.Failures = 0;
                            SetMode(connection, DanmakuModerationStreamMode.Streaming);
                            break;
                    }
                }
                eventName = null;
                data.Clear();
                hasData = false;
                frameOversized = false;
                continue;
            }

            if (line[0] == ':')
            {
                // ": keepalive" 心跳 === 连接健康。
                gotData = true;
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
                    if (frameOversized)
                        break;
                    if (data.Length + value.Length + 1 > MaxFrameDataChars)
                    {
                        frameOversized = true;
                        data.Clear();
                        _log.Warn("管理实时订阅单帧数据超限，已丢弃");
                    }
                    else
                    {
                        if (hasData)
                            data.Append('\n');
                        data.Append(value);
                        hasData = true;
                    }
                    break;
            }
        }

        return gotData;
    }

    private void DispatchWordReview(ModerationConnection connection, string payload)
    {
        if (payload.Length == 0 || ReviewArrived is not { } handler)
            return;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return;
            if (!DanmakuWordReview.TryParse(document.RootElement, out DanmakuWordReview? record) || record is null)
            {
                _log.Warn("人工复核推送解析失败，已跳过（字段不认识）");
                return;
            }
            Publish(connection, handler, record);
        }
        catch (JsonException)
        {
            _log.Warn("人工复核推送不是合法 JSON，已跳过");
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
        }
    }

    /// <summary>降级成轮询：一次性，降到轮询就不再回头试 SSE（等到下一次权限 / 登录变化重启）。</summary>
    private void Degrade(ModerationConnection connection, string reason)
    {
        if (connection.Degraded)
            return;
        connection.Degraded = true;
        connection.Failures = 0;
        _log.Info($"人工复核实时订阅降级为轮询（{reason}）");
        SetMode(connection, DanmakuModerationStreamMode.Polling);
    }

    private async Task PollLoopAsync(ModerationConnection connection, CancellationToken token)
    {
        SetMode(connection, DanmakuModerationStreamMode.Polling);
        while (!token.IsCancellationRequested)
        {
            if (_disposed || !_actions.IsSignedIn || !_actions.CanModerate)
                break;

            DanmakuWordReviewPage page = await _actions
                .ListWordReviewsAsync("pending", PollLimit, null, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || _connection != connection)
                break;

            switch (page.Outcome)
            {
                case DanmakuAdminOutcome.Ok:
                    connection.Failures = 0;
                    try
                    {
                        Publish(connection, QueuePolled, page.Records);
                    }
                    catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
                    {
                        _ = error;
                    }
                    break;
                case DanmakuAdminOutcome.NotDeployed:
                    _log.Info("管理接口未开放：暂停复核轮询（打开管理面板时会按需拉一次）");
                    SetMode(connection, DanmakuModerationStreamMode.Idle);
                    return;
                case DanmakuAdminOutcome.NotPermitted:
                case DanmakuAdminOutcome.Unauthorized:
                    _actions.InvalidateModeration($"复核轮询被拒：{page.Detail}");
                    SetMode(connection, DanmakuModerationStreamMode.Idle);
                    return;
                case DanmakuAdminOutcome.Offline:
                case DanmakuAdminOutcome.Unavailable:
                    _log.Warn($"复核轮询失败（第 {++connection.Failures} 次）：{page.Detail}");
                    break;
                default:
                    _log.Warn($"复核轮询失败：{page.Detail}");
                    break;
            }

            TimeSpan wait = _quiet() ? PollQuiet : PollActive;
            try
            {
                await Task.Delay(wait, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        SetMode(connection, DanmakuModerationStreamMode.Idle);
    }

    private void Publish<T>(ModerationConnection connection, Action<T>? listeners, T value) =>
        ModerationConnection.Post(_post, listeners, value, () => !_disposed && _connection == connection);

    private void PublishIdle() => ModerationConnection.Post(_post, ModeChanged, DanmakuModerationStreamMode.Idle,
        () => !_disposed && _connection == null);

    private void SetMode(ModerationConnection connection, DanmakuModerationStreamMode mode)
    {
        if (connection.Mode == mode) return;
        connection.Mode = mode;
        Publish(connection, ModeChanged, mode);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop("插件关闭");
        ReviewArrived = null;
        ReceiptsArrived = null;
        QueuePolled = null;
        ModeChanged = null;
    }
}
