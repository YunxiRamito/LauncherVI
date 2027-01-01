using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 账号弹幕外观偏好（弹幕颜色 <c>color</c> + 装备的身份标签 <c>rankTags</c>）的<b>唯一读写入口</b>。
///
/// <para><b>为什么要有这一层：</b>插件里的 🎨 样式面板和启动器的「设置 → 账号 → 同步网站弹幕偏好」
/// 改的是<b>同一份</b>账号偏好，服务端只有 <c>/api/launcher/preferences</c> 这一个真相源
/// （字段名 <c>color</c> / <c>rankTags</c>）。插件这边<b>不再存第二份</b>：插件设置
/// （<c>settings.json</c>）里只有字号、透明度、轨道、群标签这些"本地观感"，颜色与身份标签一律现取。</para>
///
/// <para><b>读：</b>带 TTL（<see cref="CacheTtlSeconds"/> 秒）的缓存 + 单飞；过期才发一次请求。
/// 缓存只是"刚刚读过什么"的短期记忆，不是真相源 —— 任何一次成功的读都会整份替换它。</para>
///
/// <para><b>写：</b>写穿（write-through）：先 PUT 服务器，成功后立刻把结果写回缓存并广播
/// <see cref="Changed"/>。失败分两种：</para>
/// <list type="bullet">
/// <item><b>可以重试</b>（没连上 / 超时 / 429 / 5xx）：把这一笔挂成<b>待同步</b>（最后一笔覆盖前一笔），
///       下一次心跳或发送前自动重发，面板明说"已排队，恢复后自动同步"，绝不静默丢；</item>
/// <item><b>不可重试</b>（401 登录过期 / 400 / 403 挡下）：不排队，交给面板回滚并说清原因。</item>
/// </list>
///
/// <para><b>失效点：</b>保存成功、账号切换（登录 / 退出 / 换人）、TTL 到期、心跳发现服务端值变了、
/// 样式面板打开时强制读一次。任何一个失效点都只做一件事：让"下一次读"真的去问服务器。</para>
/// </summary>
internal sealed class DanmakuPreferenceHub
{
    /// <summary>发送弹幕或查看样式时，最多复用 15 秒内的偏好。空闲时仅每两分钟检查更新。</summary>
    internal const int CacheTtlSeconds = 15;

    private readonly TimeProvider _clock;

    private readonly DanmakuActions _actions;
    private readonly IPluginLog _log;
    private readonly object _gate = new();

    private DanmakuPreferencesResult? _snapshot;
    private long _fetchedAt;
    private int _generation;
    private Task<DanmakuPreferencesResult>? _inFlight;
    private PendingWrite? _pending;

    internal DanmakuPreferenceHub(DanmakuActions actions, IPluginLog log, TimeProvider? clock = null)
    {
        _actions = actions;
        _log = log;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>偏好真的变了（首次读到、本地保存成功、心跳发现服务端不同、账号切换后重读）。</summary>
    internal event EventHandler<DanmakuPreferenceChangedEventArgs>? Changed;

    /// <summary>上一次成功读到的偏好；从未读到过为 null（离线首启就是这种）。</summary>
    internal DanmakuPreferencesResult? Snapshot
    {
        get
        {
            lock (_gate)
                return _snapshot;
        }
    }

    /// <summary>离线 / 5xx 时排队着的那一笔（最后一笔覆盖前一笔）。</summary>
    internal bool HasPendingWrite
    {
        get
        {
            lock (_gate)
                return _pending is not null;
        }
    }

    /// <summary>
    /// 让缓存失效。账号换了（登录 / 退出 / 换人）必须调它：上一个人的配色不能跟着下一个人的名义发出去。
    /// </summary>
    internal void Invalidate(string reason)
    {
        lock (_gate)
        {
            _generation++;
            _snapshot = null;
            _fetchedAt = 0;
            _inFlight = null;
            // 待同步的这一笔属于上一个账号，不能换人之后再替别人提交。
            _pending = null;
        }
        _log.Info($"账号外观偏好缓存已失效：{reason}");
    }

    /// <summary>
    /// 读偏好。<paramref name="force"/> 为 false 且缓存还新鲜时直接返回缓存，一个请求都不发；
    /// 同时进来的多次读共用同一趟请求（单飞），免得面板一开就打一串。
    /// </summary>
    internal Task<DanmakuPreferencesResult> GetAsync(bool force, CancellationToken cancel = default) =>
        ReadAsync(force ? TimeSpan.Zero : TimeSpan.FromSeconds(CacheTtlSeconds), cancel);

    private Task<DanmakuPreferencesResult> ReadAsync(TimeSpan maxAge, CancellationToken cancel)
    {
        DanmakuPreferencesResult? cached;
        Task<DanmakuPreferencesResult>? flight;
        lock (_gate)
        {
            cached = _snapshot is not null && _clock.GetElapsedTime(_fetchedAt) < maxAge ? _snapshot : null;
            flight = cached is null ? _inFlight : null;
            if (cached is null && flight is null)
            {
                flight = FetchAsync(_generation, cancel);
                _inFlight = flight;
            }
        }

        return cached is not null ? Task.FromResult(cached) : AwaitFlightAsync(flight!);
    }

    private async Task<DanmakuPreferencesResult> AwaitFlightAsync(Task<DanmakuPreferencesResult> flight)
    {
        try
        {
            return await flight.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_inFlight, flight))
                    _inFlight = null;
            }
        }
    }

    private async Task<DanmakuPreferencesResult> FetchAsync(int generation, CancellationToken cancel)
    {
        DanmakuPreferencesResult result;
        try
        {
            result = await _actions.GetPreferencesAsync(cancel).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // 动作层已经把网络与 JSON 问题变成结果对象，这里只兜底不可预料的解析异常。
            _log.Warn($"读取账号外观偏好异常（{error.GetType().Name}）：{error.Message}");
            return new DanmakuPreferencesResult(false, [], [], [], "default", null, "读取账号外观偏好异常");
        }

        if (!result.Ok)
        {
            // 读失败不改缓存：旧值仍是"上一次读到的真值"，离线时发送继续沿用它。
            _log.Info($"读取账号外观偏好失败：{result.Detail}");
            return result;
        }

        ApplyRemote(result, generation);
        return result;
    }

    private void ApplyRemote(DanmakuPreferencesResult result, int generation)
    {
        DanmakuPreferencesResult? previous;
        lock (_gate)
        {
            if (generation != _generation)
                return;
            previous = _snapshot;
            _snapshot = result;
            _fetchedAt = _clock.GetTimestamp();
        }

        // 首读也算"变了"：面板正等着这几个值把勾选与色块画出来。
        if (previous is not null && SameSelection(previous, result))
        {
            _log.Info($"账号外观偏好已同步（颜色 {result.SelectedColor} · 标签 {DescribeTags(result.SelectedRankTags)}）");
            return;
        }

        _log.Info($"账号外观偏好已读取（颜色 {result.SelectedColor} · 标签 {DescribeTags(result.SelectedRankTags)}）");
        RaiseChanged(new DanmakuPreferenceChangedEventArgs(result, DanmakuPreferenceChangeOrigin.Server));
    }

    /// <summary>
    /// 保存偏好。成功 → 缓存跟着换成服务器确认过的值；可重试失败 → 排成一笔待同步并如实告诉调用方；
    /// 不可重试失败 → 原样返回，由面板回滚并显示原因。
    /// </summary>
    internal async Task<DanmakuPreferencesSaveResult> SaveAsync(string color, IReadOnlyList<string>? rankTags,
        CancellationToken cancel = default)
    {
        if (!_actions.IsSignedIn)
            return new DanmakuPreferencesSaveResult(false, DanmakuLocale.PreferenceSignInRequired(null));

        DanmakuPreferencesSaveResult result;
        try
        {
            result = await _actions.SavePreferencesAsync(color, rankTags, cancel).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log.Warn($"保存账号外观偏好异常（{error.GetType().Name}）：{error.Message}");
            return new DanmakuPreferencesSaveResult(false, "保存账号外观偏好异常") { Retryable = true };
        }

        if (result.Ok)
        {
            MarkLocal(result.SavedColor, result.SavedRankTags);
            ClearPending("已同步到账号");
            return result;
        }

        if (result.Retryable)
        {
            QueuePending(color, rankTags, result.Detail);
            return result with { Queued = true };
        }

        return result;
    }

    /// <summary>把排队的那一笔重发一次（心跳、发送前、样式面板打开时都会顺手调）。</summary>
    internal async Task<bool> FlushPendingAsync(CancellationToken cancel = default)
    {
        PendingWrite? queued;
        lock (_gate)
            queued = _pending;
        if (queued is not { } pending || !_actions.IsSignedIn)
            return false;

        DanmakuPreferencesSaveResult result;
        try
        {
            result = await _actions.SavePreferencesAsync(pending.Color, pending.RankTags, cancel).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log.Warn($"补发账号外观偏好异常（{error.GetType().Name}）：{error.Message}");
            return false;
        }

        if (result.Ok)
        {
            MarkLocal(result.SavedColor, result.SavedRankTags);
            ClearPending("排队的那一笔已补发");
            return true;
        }

        if (!result.Retryable)
        {
            // 401 / 403 这类重试也没用的失败：丢掉排队，别让界面一直显示"待同步"。
            ClearPending($"补发失败且不可重试：{result.Detail}");
        }
        return false;
    }

    // Presence stays on its 20-second cadence. Retry writes every tick, even when idle.
    internal async Task RefreshOnPresenceAsync(bool styleOpen, CancellationToken cancel)
    {
        if (!_actions.IsSignedIn) return;
        await FlushPendingAsync(cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        var maxAge = styleOpen ? TimeSpan.FromSeconds(CacheTtlSeconds) : TimeSpan.FromMinutes(2);
        await ReadAsync(maxAge, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// 发送前的一次保鲜：先把排队的那一笔补发，再按 TTL 判断要不要重读。
    /// 失败不影响发送 —— 沿用上一次读到的值，绝不让一次网络抖动挡住玩家发弹幕。
    /// </summary>
    internal async Task<bool> RefreshBeforeSendAsync(CancellationToken cancel = default)
    {
        if (!_actions.IsSignedIn)
            return false;

        if (HasPendingWrite)
            await FlushPendingAsync(cancel).ConfigureAwait(false);

        DanmakuPreferencesResult result = await GetAsync(force: false, cancel).ConfigureAwait(false);
        if (!result.Ok)
            _log.Info($"发送前刷新账号外观失败（{result.Detail}）：沿用上一次读到的值");
        return result.Ok;
    }

    private void MarkLocal(string color, IReadOnlyList<string>? rankTags)
    {
        DanmakuPreferencesResult? next = null;
        lock (_gate)
        {
            DanmakuPreferencesResult? current = _snapshot;
            string selectedColor = string.IsNullOrWhiteSpace(color) ? "default" : color.Trim();
            if (current is null)
            {
                next = new DanmakuPreferencesResult(true, [selectedColor], [], [], selectedColor, rankTags, string.Empty);
            }
            else
            {
                next = current with
                {
                    Ok = true,
                    SelectedColor = selectedColor,
                    SelectedRankTags = rankTags,
                    Detail = string.Empty,
                };
            }
            _snapshot = next;
            _fetchedAt = _clock.GetTimestamp();
        }

        RaiseChanged(new DanmakuPreferenceChangedEventArgs(next, DanmakuPreferenceChangeOrigin.Local));
    }

    private void QueuePending(string color, IReadOnlyList<string>? rankTags, string reason)
    {
        lock (_gate)
        {
            _pending = new PendingWrite(string.IsNullOrWhiteSpace(color) ? "default" : color.Trim(),
                rankTags is null ? null : [.. rankTags]);
        }
        _log.Warn($"保存账号外观偏好没成功（{reason}）：这一笔已排队，恢复后自动同步");
    }

    private void ClearPending(string reason)
    {
        bool had;
        lock (_gate)
        {
            had = _pending is not null;
            _pending = null;
        }
        if (had)
            _log.Info($"账号外观偏好待同步队列：{reason}");
    }

    private void RaiseChanged(DanmakuPreferenceChangedEventArgs args)
    {
        try
        {
            Changed?.Invoke(this, args);
        }
        catch (Exception error)
        {
            _log.Warn($"账号外观偏好变更通知失败（{error.GetType().Name}）：{error.Message}");
        }
    }

    private static bool SameSelection(DanmakuPreferencesResult left, DanmakuPreferencesResult right) =>
        string.Equals(left.SelectedColor, right.SelectedColor, StringComparison.Ordinal) &&
        SameTags(left.SelectedRankTags, right.SelectedRankTags);

    private static bool SameTags(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        if (left is null || right is null)
            return left is null && right is null;
        if (left.Count != right.Count)
            return false;
        for (int index = 0; index < left.Count; index++)
        {
            if (!string.Equals(left[index], right[index], StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static string DescribeTags(IReadOnlyList<string>? tags) =>
        tags is null ? "自动档" : tags.Count == 0 ? "不挂" : string.Join('+', tags);

    /// <summary>排队中的一笔：整份覆盖（last write wins），不做多笔合并 —— 玩家最后一次选择就是他想要的。</summary>
    private readonly record struct PendingWrite(string Color, IReadOnlyList<string>? RankTags);
}

/// <summary>改动来源：本地保存 / 服务端读取 / 账号切换后重读。</summary>
internal enum DanmakuPreferenceChangeOrigin
{
    /// <summary>插件里刚保存成功（写穿回缓存）。</summary>
    Local,

    /// <summary>从服务器读到，且和上一次不一样（可能是启动器设置页改的）。</summary>
    Server,
}

internal sealed class DanmakuPreferenceChangedEventArgs : EventArgs
{
    internal DanmakuPreferenceChangedEventArgs(DanmakuPreferencesResult preferences, DanmakuPreferenceChangeOrigin origin)
    {
        Preferences = preferences;
        Origin = origin;
    }

    internal DanmakuPreferencesResult Preferences { get; }
    internal DanmakuPreferenceChangeOrigin Origin { get; }
}
