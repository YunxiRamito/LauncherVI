using LauncherVI.Plugins;
using Microsoft.UI.Xaml;

namespace LauncherV.Danmaku;

/// <summary>
/// 内置 WinUI 弹幕组件：把站点 <c>/api/danmaku/events</c> 的实时弹幕流画成贴在主页右下角的 WinUI 卡片流，
/// 跟随启动器个性化样式（浅色/深色/高对比度、主题色、Win11 圆角/Win10 方角）。
///
/// 交互职责完全解耦：
/// <list type="bullet">
/// <item>输入条默认收起，点击入口展开，点击其他区域收起；</item>
/// <item>输入条缩回为右下角按钮时，弹幕流保持显示、继续收实时推送，不中断不重放；</item>
/// <item>窗口最小化时自动暂停渲染，恢复后继续接收新弹幕。</item>
/// </list>
/// </summary>
internal sealed class DanmakuComponent : IOverlaySurfaceProvider, IPluginSettingsObserver
{
    internal Microsoft.UI.Xaml.Controls.Button? ToggleButton => _session?.ToggleButton;
    private IPluginHost? _host;
    private DanmakuSession? _session;
    private readonly HashSet<string> _seenMentions = new();
    private readonly Queue<string> _mentionOrder = new();

    private bool Remember(string id, CancellationToken token)
    {
        lock (_seenMentions)
        {
            if (token.IsCancellationRequested || !_seenMentions.Add(id)) return false;
            _mentionOrder.Enqueue(id);
            if (_mentionOrder.Count > 2048) _seenMentions.Remove(_mentionOrder.Dequeue());
            return true;
        }
    }

    public void Initialize(IPluginHost host) => _host = host;
    public void OnSettingsChanged() => _session?.OnSettingsChanged();
    public void Shutdown() => Interlocked.Exchange(ref _session, null)?.Shutdown();

    public FrameworkElement? CreateOverlay(IOverlayContext context)
    {
        if (_host is null)
        {
            context.Log.Warn("宿主还没就绪，跳过浮层");
            return null;
        }
        Shutdown();
        var session = _session = new DanmakuSession(_host, Remember);
        var root = session.CreateOverlay(context);
        if (root is null) Interlocked.CompareExchange(ref _session, null, session);
        return root;
    }
}

internal sealed class DanmakuSession(IPluginHost host, Func<string, CancellationToken, bool> remember)
{
    private readonly IPluginHost _host = host;
    internal Microsoft.UI.Xaml.Controls.Button? ToggleButton => _overlay?.ToggleButton;
    private IDanmakuNotifications? _notice;
    private CancellationTokenSource? _mentionLifetime;
    private DateTimeOffset _connectedAt;
    private volatile bool _minimized;
    private DanmakuSettings? _settings;
    private DanmakuTheme? _theme;
    private DanmakuCanvas? _canvas;
    private DanmakuOverlay? _overlay;
    private DanmakuActions? _actions;
    private DanmakuStream? _stream;
    private IHostWindowState? _window;
    private IPluginLog? _log;
    private EventHandler<bool>? _minimizedHandler;

    internal void OnSettingsChanged()
    {
        try
        {
            _settings?.Reload();
            _actions?.OnSettingsChanged();
            _overlay?.ApplySettings();
            _canvas?.ApplySettings();
            _log?.Info($"设置已更新：{_settings?.Describe() ?? "（未挂载）"}");
        }
        catch (Exception error)
        {
            _log?.Error("应用新设置失败", error);
        }
    }

    public FrameworkElement? CreateOverlay(IOverlayContext context)
    {
        try
        {
            var settings = new DanmakuSettings(context.Settings);
            settings.EnsureDefaultsWritten();
            _settings = settings;
            _log = context.Log;
            context.Log.Info($"内置弹幕启动：{settings.Describe()}");

            _theme = new DanmakuTheme(context);
            // 身份标签直接问宿主要主界面那枚（带金属薄膜动效），不自绘一份静帧副本。
            _canvas = new DanmakuCanvas(context, settings, _theme, _host.Badges);
            _stream = new DanmakuStream(context.Log, _host.Http,
                () => _settings?.StreamUrl ?? DanmakuSettings.DefaultStreamUrl);
            _actions = new DanmakuActions(context.Log, _host.Http, context.Settings,
                () => _stream?.ActiveStreamUrl ?? _settings?.StreamUrl ?? DanmakuSettings.DefaultStreamUrl, _stream.Mutes, _host.Account);

            _notice = _host.Services.TryGet<IDanmakuNotifications>();
            _overlay = new DanmakuOverlay(context, _theme, _canvas, _actions, _host.Badges,
                () => _notice?.CurrentUid ?? 0, _host.RequestRefresh);
            _mentionLifetime = new CancellationTokenSource();
            var token = _mentionLifetime.Token;
            _connectedAt = DateTimeOffset.UtcNow;
            _stream.ThinkingChanged += t =>
            {
                _canvas?.SetThinking(t);
                _overlay?.SetThinking(t);
            };
            _stream.LikeReceived += l =>
            {
                _canvas?.ApplyLike(l.MessageId, l.Count, fromStream: true);
                _overlay?.ApplyLikeFromStream(l.MessageId, l.Count);
            };
            _stream.Removed += id =>
            {
                _canvas?.RemoveMessage(id);
                _overlay?.RemoveMessage(id);
                _overlay?.ClearThinking(id);
            };
            _stream.AvailabilityChanged += active =>
            {
                if (!active)
                    _canvas?.ClearAllThinking();
                _overlay?.ApplyAvailability(active);
            };
            _stream.ConnectionChanged += connected => _overlay?.ApplyStreamConnection(connected);
            _stream.Received += message => OnMessage(message, token);

            _window = context.Window;
            _minimizedHandler = (_, _) => ApplyPause();
            _window.MinimizedChanged += _minimizedHandler;
            ApplyPause();

            _stream.Start();
            return _overlay.Root;
        }
        catch (Exception error)
        {
            context.Log.Error("弹幕浮层初始化失败", error);
            Shutdown();
            return null;
        }
    }

    private void OnMessage(DanmakuMessage message, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        if (message.MentionAll || message.Mentions.Count > 0)
            _ = NotifyMentionAsync(message, token);
        if (_minimized) return;
        _canvas?.Submit(message);
        _overlay?.OnLiveMessage(message);
        // 只有哦鲸鲸的回复才收起对应那问的思考；普通玩家「引用同一条问题」不是回复。
        if (message.IsAiReply && !string.IsNullOrEmpty(message.ReplyTo))
            _overlay?.NoteReply(message.ReplyTo);
    }

    /// <summary>
    /// 暂停判定只看窗口最小化；输入条缩回时弹幕流照常保持显示与更新。
    /// </summary>
    private async Task NotifyMentionAsync(DanmakuMessage message, CancellationToken token)
    {
        try
        {
            var notices = _notice;
            var actions = _actions;
            if (notices is null || actions is null || !actions.TrustedStream || message.Id.Length == 0 ||
                !DateTimeOffset.TryParse(message.CreatedAt, out var sent) || sent < _connectedAt.AddSeconds(-2) ||
                sent < DateTimeOffset.UtcNow.AddMinutes(-2)) return;
            long uid = notices.CurrentUid;
            if (!message.MentionAll && (uid <= 0 || !message.Mentions.Any(id => id == uid))) return;
            if (!remember(message.Id, token)) return;
            bool deferred = notices.IsDeferred(message.MentionAll);
            if (message.MentionAll && await actions.ReceiptAsync(message.Id, deferred, token).ConfigureAwait(false)) return;
            if (token.IsCancellationRequested || uid != notices.CurrentUid) return;
            bool lastDeferred = deferred;
            notices.Mention(message.Id, message.Nickname, message.Text, message.MentionAll, message.MentionAll ? held =>
            {
                if (held != lastDeferred && !token.IsCancellationRequested && uid == notices.CurrentUid)
                {
                    lastDeferred = held;
                    _ = actions.ReceiptAsync(message.Id, held, token);
                }
            } : null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log?.Warn("Mention delivery: " + ex.GetType().Name);
        }
    }

    private void ApplyPause()
    {
        bool minimized = _window?.IsMinimized ?? false;
        _minimized = minimized;
        _canvas?.SetPaused(minimized);
        _stream?.SetPaused(minimized);
    }

    public void Shutdown()
    {
        if (Interlocked.Exchange(ref _mentionLifetime, null) is { } mentions)
            _ = DanmakuCancellation.StopAsync(mentions);
        _notice = null;
        var stream = _stream;
        var canvas = _canvas;
        var overlay = _overlay;
        var actions = _actions;
        var theme = _theme;
        var window = _window;
        var handler = _minimizedHandler;

        _stream = null;
        _canvas = null;
        _overlay = null;
        _actions = null;
        _theme = null;
        _window = null;
        _minimizedHandler = null;

        if (window is not null && handler is not null)
        {
            try
            {
                window.MinimizedChanged -= handler;
            }
            catch (Exception error)
            {
                _ = error;
            }
        }

        try { stream?.Dispose(); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException) { _ = error; }

        try { overlay?.Dispose(); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException) { _ = error; }

        try { actions?.Dispose(); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException) { _ = error; }

        try { canvas?.Dispose(); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException) { _ = error; }

        try { theme?.Dispose(); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException) { _ = error; }
    }
}
