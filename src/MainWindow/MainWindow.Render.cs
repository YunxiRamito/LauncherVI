using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace LauncherVI;

/// <summary>
/// 窗口最小化时把主题画布停掉，声音照常放。
/// <para>
/// 主题场景是一个铺满整窗、每帧都在变的 WebView2 画布。最小化之后它照样在渲染，
/// DWM 也照样为它做合成 —— 实测启动器开着时 dwm 从 27% 涨到 68%。所以最小化就把整个
/// 场景层折叠起来（从合成树里摘出去），恢复时再放回来。
/// </para>
/// <para>
/// 在最小化或明确收进托盘时停，切到后台/失焦不停 —— 那样画面会在用户点别处时莫名其妙冻住。
/// 音频是独立的 MediaPlayer，不受这里影响：最小化时只剩音乐在放。
/// </para>
/// <para>
/// 折叠/恢复不能只看 VisibilityChanged 的 Visible：那个值说的是「窗口此刻是不是可见」，
/// 里面混着不止「最小化」一种情况（窗口还没真正显示出来、正在隐藏时它也会报 false）。
/// 一报 false 就折叠，WebView2 立刻掉出合成树、Chromium 停掉 rAF，JS 侧任何兜底都没机会跑，
/// 表现就是画面静止。所以判定以 OverlappedPresenter 的状态为准：只有真的最小化才挂起。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    private bool _renderSuspendWired;
    private bool _hiddenInTray;
    private bool _themeSurfaceSuspended;
    private bool _waitingForShellPaint;
    private int _restoreGeneration;
    private readonly WindowEcoQoS _windowEcoQoS = new();
    private readonly GameBackgroundPolicy _gameBackground = new();

    // 最小化不会触发 Unloaded。让循环动效跟随宿主状态，动态创建的控件也要读一次当前值。
    internal static void TrackLoopingMotion(FrameworkElement element, Action<bool> setVisible)
    {
        HostWindowState? host = null;
        void OnMinimized(object? sender, bool minimized) => setVisible(!minimized);
        element.Loaded += (_, _) =>
        {
            host = App.LauncherWindow?._hostWindowState;
            if (host is not null)
                host.MinimizedChanged += OnMinimized;
            setVisible(host?.IsMinimized != true);
        };
        element.Unloaded += (_, _) =>
        {
            if (host is not null)
                host.MinimizedChanged -= OnMinimized;
            host = null;
            setVisible(false);
        };
    }

    private async Task ResumeWallpaperAfterPaintAsync(int generation)
    {
        await AwaitShellPaintAsync();
        if (_closed || generation != _restoreGeneration) return;
        _waitingForShellPaint = false;
        UpdateWallpaperPlaybackState();
    }

    /// <summary>装好最小化暂停/恢复的钩子；重复调用无副作用。</summary>
    internal void WireRenderSuspension()
    {
        if (_renderSuspendWired)
            return;

        _renderSuspendWired = true;
        // 帧停摆自愈要问的就是「窗口到底可不可见」，只有窗口拿得到 Presenter 状态，
        // 所以折叠/恢复的裁决留在这一侧，播放控件只发出请求。
        ThemePlayback.SurfaceRepairRequested += reason => EnsureThemeSurfaceVisible(reason);
        // AppWindow.Changed 的 DidVisibilityChange 在最小化时并不报给我们（实测没触发），
        // Window.VisibilityChanged 才是专门为这个状态开的。
        VisibilityChanged += (_, args) =>
        {
            ApplyThemeSurfaceState(args.Visible ? "可见性事件：显示" : "可见性事件：隐藏");
        };
        // VisibilityChanged can arrive before the presenter has changed state.
        var window = AppWindow;
        window.Changed += RenderWindowChanged;
        Closed += (_, _) => window.Changed -= RenderWindowChanged;
        // 兜底二：窗口被激活说明它确实在屏幕上（最小化时不会走到这里），把场景层对一遍。
        Activated += (_, args) =>
        {
            if (_closed || args.WindowActivationState == WindowActivationState.Deactivated)
                return;
            ApplyThemeSurfaceState("窗口激活");
        };
        // 兜底三：布局从 0 恢复成真实尺寸时同理 —— 有些恢复路径只报尺寸不报可见性。
        Root.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0 || args.NewSize.Height <= 0)
                return;
            ApplyThemeSurfaceState("窗口尺寸恢复");
        };
        Engine.LauncherLog.Write("theme", "已装好最小化暂停钩子");
    }

    private void RenderWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_closed && (args.DidPresenterChange || args.DidVisibilityChange || args.DidSizeChange))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ReadMinimizedState() is bool minimized && minimized != _themeSurfaceSuspended)
                    ApplyThemeSurfaceState("窗口状态确认");
            });
    }

    /// <summary>
    /// 按「窗口是不是真的最小化了」决定挂起与否。
    /// <para>
    /// Visible=false 不等于最小化：窗口还没显示出来、正在隐藏的时候它也会报 false，
    /// 而那些时候折叠场景层等于把渲染器关在盒子外面（折叠的元素不进合成树，rAF 直接停）。
    /// 用 Presenter.State 和 IsIconic 判断最小化，这类「假隐藏」就不再折叠任何东西；
    /// 事件到达时 Presenter 状态可能还没翻到 Minimized，所以延后一拍再确认。
    /// 恢复时复用已有的壁纸与小组件画面，避免两次重排。
    /// </para>
    /// </summary>
    private void ApplyThemeSurfaceState(string reason)
    {
        if (ReadMinimizedState() is not bool minimized)
            return;
        if (minimized) FinishHorizonTransition();
        SyncHomeMotionWithWindow(minimized);
        SetThemeSurfaceSuspended(minimized, $"{reason}·最小化={minimized}");
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);

    // 关闭过程中，最后一次可见性通知可能早于 Closed 到达，此时 WinUI
    // 已无法提供 AppWindow。状态未知时跳过渲染操作，不要误判为恢复。
    private bool? ReadMinimizedState()
    {
        if (_closed)
            return null;
        if (_hiddenInTray)
            return true;
        try
        {
            var window = AppWindow;
            if (window is null)
                return null;
            return window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }
                || IsIconic(Win32Interop.GetWindowFromWindowId(window.Id));
        }
        catch (Exception error) when (error is ArgumentException or ObjectDisposedException ||
            error is COMException { HResult: unchecked((int)0x80000013) }) // RO_E_CLOSED
        {
            return null;
        }
    }

    private bool IsWindowMinimized() => ReadMinimizedState() != false;

    private void SetThemeSurfaceSuspended(bool suspended, string reason)
    {
        if (_themeSurfaceSuspended == suspended)
        {
            if (!suspended) ThemePlayback.EnsureSurfaceVisible(reason);
            return;
        }
        _themeSurfaceSuspended = suspended;
        if (!suspended) ResumeHorizon();
        ThemePlayback.SetWindowMinimized(suspended);
        ThemePlayback.SetSurfaceSuspended(suspended);
        // Keep the last frame still until the shell paints. Recheck the current page
        // after the wait, since another minimize or navigation can intervene.
        int generation = ++_restoreGeneration;
        _waitingForShellPaint = !suspended && WallpaperLayer.HasWebWallpaper;
        UpdateWallpaperPlaybackState();
        SyncBackgroundTimers();
        if (_waitingForShellPaint) _ = ResumeWallpaperAfterPaintAsync(generation);
        // 插件浮层要的「窗口有没有最小化」就取这一个判定：这里已经是全启动器唯一的权威
        // 来源（Presenter.State + IsIconic 兜底），插件再自己 P/Invoke 一遍只会得出不一样的答案。
        _hostWindowState.SetMinimized(suspended);
        ApplyOverlayVisibility();
        if (!suspended)
            ThemePlayback.EnsureSurfaceVisible(reason);
        Engine.LauncherLog.Write("theme",
            suspended
                ? $"窗口最小化，已停止主题画布渲染（音乐继续）：{reason}"
                : $"窗口恢复，继续主题画布渲染：{reason}");
    }

    /// <summary>把场景层拉回可见；真在最小化时不抢，折叠是有意的。</summary>
    private void EnsureThemeSurfaceVisible(string reason)
    {
        if (_closed || IsWindowMinimized()) return;
        SetThemeSurfaceSuspended(false, reason);
    }

    private void SyncBackgroundTimers()
    {
        if (_closed) return;
        bool playing = GameSettingsSession.IsRunning;
        bool hidden = _hiddenInTray || _themeSurfaceSuspended;
        bool lowPower = hidden || playing;
        bool leavingLowPower = _timersLowPower && !lowPower;
        _timersLowPower = lowPower;
        _windowEcoQoS.SetEnabled(playing && hidden);
        _portWatchClient?.SetPollingPaused(playing && hidden);
        SyncHiddenGameVisuals();
        if (!playing) ResumeDeferredContentCheck();

        TimeSpan desiredOnlineInterval = GameBackgroundPolicy.OnlineInterval(playing, hidden, OnlineStatusFlyout.IsOpen);
        if (_onlineStatusTimer.Interval != desiredOnlineInterval)
            _onlineStatusTimer.Interval = desiredOnlineInterval;

        if (_greetingTimerEnabled)
        {
            if (lowPower)
            {
                if (_greetingTimer.IsRunning) _greetingTimer.Stop();
            }
            else if (!_greetingTimer.IsRunning)
            {
                _greetingTimer.Start();
            }
        }

        if (leavingLowPower)
        {
            LauncherOnlineStatus.Tick();
            ProcessNotices();
            if (_greetingTimerEnabled &&
                LauncherOnlineStatus.Current.Mode == OnlineMode.Normal &&
                DateTimeOffset.UtcNow - _lastGreetingTickUtc >= TimeSpan.FromSeconds(30))
            {
                _lastGreetingTickUtc = DateTimeOffset.UtcNow;
                _ = RefreshGreetingPresenceAsync();
                RefreshAccountPreferences(force: false);
            }
        }
    }
}
