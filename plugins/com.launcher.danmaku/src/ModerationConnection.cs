namespace LauncherV.Danmaku;

/// <summary>实时订阅现在跑在哪条腿上。</summary>
internal enum DanmakuModerationStreamMode
{
    /// <summary>没在跑（未登录 / 没有管理权限 / 接口未开放 / 已停止）。</summary>
    Idle,

    /// <summary>正在连 SSE。</summary>
    Connecting,

    /// <summary>SSE 已连上（收到过 <c>event: ready</c> 或一条复核）。</summary>
    Streaming,

    /// <summary>已降级成定时轮询。</summary>
    Polling,
}

internal sealed class ModerationConnection
{
    internal bool Degraded;
    internal int Failures;
    internal volatile DanmakuModerationStreamMode Mode;

    internal static void Post<T>(Func<Action, bool> enqueue, Action<T>? listeners, T value, Func<bool> current)
    {
        if (listeners != null && current())
            enqueue(() => Publish(listeners, value, current));
    }

    internal static void Publish<T>(Action<T>? listeners, T value, Func<bool> current)
    {
        if (listeners == null) return;
        foreach (Action<T> listener in listeners.GetInvocationList())
        {
            if (!current()) return;
            try { listener(value); }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
        }
    }
}
