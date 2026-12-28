using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>收进托盘多久之后释放界面内存。太短会让“刚关掉又点开”变卡。</summary>
    private static readonly TimeSpan TrayMemoryReleaseDelay = TimeSpan.FromSeconds(5);

    private LauncherTrayIcon? _tray;
    private LauncherTrayMenu? _trayMenu;
    private string? _trayMenuLanguage;
    private DispatcherQueueTimer? _trayMemoryTimer;
    private bool _exitRequested;
    private bool _waitingForGameExit;
    private bool _handledExitGame;
    private bool _trayHintShown;
    private bool _closePromptOpen;
    private bool _uiMemoryReleased;

    /// <summary>
    /// 建托盘图标并接管“关闭窗口”。点 X 会弹一次确认（收进托盘 / 退出 / 取消）；
    /// 收进托盘后 <see cref="TrayMemoryReleaseDelay"/> 释放界面内存，避免最小化后长期占着几百兆。
    /// </summary>
    internal void InitializeTrayIcon()
    {
        if (_tray is not null)
            return;

        string icon = Path.Combine(AppContext.BaseDirectory, "assets", "launcher-vi.ico");
        try
        {
            _tray = new LauncherTrayIcon(icon, "Launcher VI", ShowFromTray, HideToTray, ExitFromTray, ShowTrayMenu);
        }
        catch (Exception error)
        {
            // 托盘建不起来（注册窗口类失败等）不能让启动器跟着起不来：
            // 没有托盘就不接管关闭，点 X 照旧退出。
            Engine.LauncherLog.Write("tray", $"托盘图标创建失败，本次不接管关闭：{error.Message}");
            return;
        }

        Engine.LauncherLog.Write("tray", $"托盘图标已创建（attached={_tray.IsAttached} icon={icon}）");
        AppWindow.Closing += Window_Closing;
        Closed += Window_TrayClosed;
    }

    private void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_waitingForGameExit && !_closingForExplicitUpdate && !Environment.HasShutdownStarted)
        {
            args.Cancel = true;
            return;
        }
        if (_exitRequested || _tray is null)
            return;

        // 关机/注销时不能把关闭拦成“收进托盘”，否则系统会被这个进程拖住。
        if (Environment.HasShutdownStarted)
            return;

        args.Cancel = true;

        // 已经弹着确认框时再点 X 直接忽略，避免叠出好几个对话框。
        if (_closePromptOpen)
            return;

        _ = PromptCloseAsync();
    }

    private async Task PromptCloseAsync()
    {
        if (_closePromptOpen || _closed)
            return;

        if (_tray is null || !_tray.IsAttached)
        {
            // 托盘没挂上（explorer 重启中等），此时“收进托盘”等于把窗口弄丢，直接退。
            ExitFromTray();
            return;
        }

        _closePromptOpen = true;
        try
        {
            // 用户记住过动作就直接执行，不再问。
            switch (LauncherTrayPreferences.CloseAction())
            {
                case LauncherCloseAction.Tray:
                    Engine.LauncherLog.Write("tray", "关闭动作已记住：收进托盘");
                    HideToTray();
                    return;
                case LauncherCloseAction.Exit:
                    Engine.LauncherLog.Write("tray", "关闭动作已记住：退出程序");
                    ExitFromTray();
                    return;
            }

            var remember = new CheckBox
            {
                Content = _text.Get("trayCloseRemember"),
                Margin = new Thickness(0, 12, 0, 0),
            };

            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(new TextBlock
            {
                Text = _text.Get("trayCloseBody"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
            });
            body.Children.Add(new TextBlock
            {
                Text = _text.Get("trayCloseHint"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
                Opacity = 0.72,
                FontSize = 12,
            });
            body.Children.Add(new TextBlock
            {
                Text = _text.Get("trayCloseSettingsHint"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
                Opacity = 0.56,
                FontSize = 12,
            });
            body.Children.Add(remember);

            // 走 LauncherDialog 工厂，背景/边框/圆角/按钮强调色才跟主题一致；
            // 正文套一层限高滚动，长文案在窄窗口里也不会被切掉。
            var dialog = LauncherDialog.Create(
                Content.XamlRoot,
                LauncherDialogTheme.FromPalette(_palette, LauncherDialogTheme.RoundedFromResources()),
                _text.Get("trayCloseTitle"),
                LauncherDialog.Scroll(body, 220),
                _text.Get("trayCloseMinimize"),
                _text.Get("trayCloseExit"),
                _text.Get("trayCloseCancel"));

            var result = await LauncherDialog.ShowSerializedAsync(dialog, "tray");

            // 记住的是“这次点了哪个”，取消不算选择。
            if (remember.IsChecked == true)
            {
                if (result == ContentDialogResult.Primary)
                    LauncherTrayPreferences.SaveCloseAction(LauncherCloseAction.Tray);
                else if (result == ContentDialogResult.Secondary)
                    LauncherTrayPreferences.SaveCloseAction(LauncherCloseAction.Exit);
            }

            switch (result)
            {
                case ContentDialogResult.Primary:
                    HideToTray();
                    break;
                case ContentDialogResult.Secondary:
                    ExitFromTray();
                    break;
            }
        }
        catch (Exception error)
        {
            // 对话框弹出失败时不静默把窗口藏进托盘，保持窗口可见并提示用户，避免用户误以为点击 X 窗口凭空消失。
            Engine.LauncherLog.Write("tray", $"关闭确认框未能显示，保持窗口可见：{error.Message}");
            ShowLauncherNotice("tray.closePromptFailed", _text.Get("trayCloseTitle"),
                TextOrFallback("trayClosePromptFailed", "无法显示关闭确认窗口，请重试或通过托盘图标菜单退出。"));
        }
        finally
        {
            _closePromptOpen = false;
        }
    }

    private void Window_TrayClosed(object sender, WindowEventArgs args)
    {
        AppWindow.Closing -= Window_Closing;
        Closed -= Window_TrayClosed;
        StopTrayMemoryTimer();
        _trayMenu?.Dispose();
        _trayMenu = null;
        _tray?.Dispose();
        _tray = null;
    }

    internal void HideToTray()
    {
        if (_closed)
            return;

        _trayMenu?.Hide();
        _hiddenInTray = true;
        AppWindow.Hide();
        ApplyThemeSurfaceState("收进托盘");

        if (!_trayHintShown)
        {
            _trayHintShown = true;
            _tray?.Notify(_text.Get("trayHintTitle"), _text.Get("trayHintBody"));
        }

        StartTrayMemoryTimer();
    }

    internal void ShowFromTray()
    {
        if (_closed)
            return;

        StopTrayMemoryTimer();

        _hiddenInTray = false;
        AppWindow.Show(activateWindow: true);
        if (!AppWindow.IsVisible)
            AppWindow.Show();

        // 隐藏期间系统可能把窗口挪到不可见区域，这里顺手拉回主屏可见处。
        if (AppWindow.Position.X < -32000 || AppWindow.Position.Y < -32000)
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            AppWindow.Move(new PointInt32(area.WorkArea.X + 80, area.WorkArea.Y + 80));
        }

        Activate();
        BringWindowToForeground();

        RestoreUiMemory();
        ApplyThemeSurfaceState("显示主窗口");
    }

    private void BringWindowToForeground()
    {
        nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == 0)
            return;

        if (TrayForegroundNative.IsIconic(hwnd))
            _ = TrayForegroundNative.ShowWindow(hwnd, TrayForegroundNative.SwRestore);

        _ = TrayForegroundNative.BringWindowToTop(hwnd);
        _ = TrayForegroundNative.SetForegroundWindow(hwnd);

        // If Windows foreground lock kept another app (e.g. the browser) in front,
        // perform a momentary topmost bump without AttachThreadInput so the window rises cleanly.
        if (TrayForegroundNative.GetForegroundWindow() != hwnd)
        {
            const uint flags = TrayForegroundNative.SwpNoMove
                | TrayForegroundNative.SwpNoSize
                | TrayForegroundNative.SwpShowWindow;
            _ = TrayForegroundNative.SetWindowPos(hwnd, TrayForegroundNative.HwndTopMost, 0, 0, 0, 0, flags);
            _ = TrayForegroundNative.SetWindowPos(hwnd, TrayForegroundNative.HwndNoTopMost, 0, 0, 0, 0, flags);
            _ = TrayForegroundNative.SetForegroundWindow(hwnd);
            Activate();
        }
    }

    internal void ExitFromTray()
    {
        if (_exitRequested)
            return;

        _exitRequested = true;
        StopTrayMemoryTimer();
        _trayMenu?.Dispose();
        _trayMenu = null;
        _tray?.Dispose();
        _tray = null;

        _ = FinishTrayExitAsync(_gameProcess);
    }

    private async Task FinishTrayExitAsync(Process? target)
    {
        // Keep the watcher alive during the grace period. Cancelling its lifetime first
        // could dispose the tracked handle before we can finish an unresponsive game.
        if (target is not null && Engine.LauncherProcess.IsRunningNoPump(target) && !Environment.HasShutdownStarted)
        {
            _waitingForGameExit = true;
            try
            {
                if (CancellingDeployment) CancelPendingLaunch(null);
                if (!_closeRequests.Requested(target))
                    _closeRequests.Record(target, TryRequestGameClose(target), Environment.TickCount64);
                if (ReferenceEquals(_gameProcess, target) && !_closed && !_closingForExplicitUpdate)
                {
                    SetLaunchHint(WaitingForGameExit);
                    UpdateForceStopButton();
                }
                // Use the existing close deadline if Stop was already clicked.
                while (!_closed && !_closingForExplicitUpdate && ReferenceEquals(_gameProcess, target)
                    && Engine.LauncherProcess.IsRunningNoPump(target))
                {
                    int remaining = _closeRequests.RemainingGraceMs(target, Environment.TickCount64);
                    if (remaining == 0) break;
                    await Task.Delay(Math.Min(40, remaining));
                }
            }
            catch (Exception error) when (error is InvalidOperationException or COMException or AggregateException)
            {
                Engine.LauncherLog.Write("tray", $"请求游戏退出失败，继续关闭启动器：{error.GetType().Name}");
            }
            finally { _waitingForGameExit = false; }
        }
        if (_closed || _closingForExplicitUpdate) return;
        if (target is not null && ReferenceEquals(_gameProcess, target))
            KillTrackedPortProcesses(target, "退出启动器");
        _handledExitGame = true;
        try { _lifetime.Cancel(); } catch { }

        // Defer Close/Exit onto the next dispatcher turn so an active ContentDialog
        // ("点 X -> 关闭程序") finishes closing cleanly instead of swallowing Close().
        var queue = DispatcherQueue;
        void FinishExit()
        {
            try { Close(); } catch { }
            try { Application.Current?.Exit(); } catch { }
            // Safety net: if a WinUI XAML island or hidden tray window keeps the message loop alive, force exit.
            _ = Task.Run(async () =>
            {
                await Task.Delay(1200).ConfigureAwait(false);
                Environment.Exit(0);
            });
        }

        if (queue is not null && !queue.TryEnqueue(DispatcherQueuePriority.Normal, FinishExit))
            FinishExit();
        else if (queue is null)
            FinishExit();
    }

    /// <summary>右键托盘图标：弹启动器样式的 WinUI 菜单（而不是系统 TrackPopupMenu）。</summary>
    private void ShowTrayMenu()
    {
        if (_closed)
            return;

        try
        {
            if (_trayMenu is not null && (_trayMenu.IsDark != _palette.IsDark || _trayMenuLanguage != _text.Language))
            {
                _trayMenu.Dispose();
                _trayMenu = null;
            }

            _trayMenu ??= new LauncherTrayMenu(
                _palette.IsDark,
                _text.Get("trayStart"),
                _text.Get("trayOpen"),
                _text.Get("traySettings"),
                _text.Get("trayExit"),
                ToggleLaunchFromTray,
                ShowFromTray,
                OpenSettingsFromTray,
                ExitFromTray);
            _trayMenuLanguage = _text.Language;

            // 主项跟着启动状态变：运行中（含正在部署/等待游戏进程）显示「停止」。
            bool running = _launchInFlight || _inlineLaunchLoading || Engine.LauncherProcess.IsRunningNoPump(_gameProcess);
            _trayMenu.SetPrimary(running ? "\uE71A" : "\uE768",
                running ? GameStopLabel : _text.Get("trayStart"));
            _trayMenu.Show();
        }
        catch (Exception error)
        {
            Engine.LauncherLog.Write("tray", $"托盘菜单弹出失败：{error.Message}");
            _trayMenu?.Dispose();
            _trayMenu = null;
        }
    }

    // 欢迎页和开场会暂时接管首页输入，但不改变按钮自身的 IsEnabled。
    private bool TrayHomeReady => !_closed && Root.IsLoaded && !_startupHomePending && !_themePlaybackHidesCaption;

    /// <summary>托盘菜单「启动 / 停止」：按当前状态二选一，和主按钮走同一套流程。</summary>
    private void ToggleLaunchFromTray()
    {
        if (_closed)
            return;

        bool running = _launchInFlight || _inlineLaunchLoading || Engine.LauncherProcess.IsRunningNoPump(_gameProcess);
        ShowFromTray();
        if (running)
        {
            ForceStopCurrentLaunch();
            return;
        }

        if (!TrayHomeReady || !LaunchButton.IsEnabled)
            return;

        _ = RunLaunchFlowAsync();
    }

    /// <summary>托盘菜单「设置」：和主界面齿轮同一个入口。</summary>
    private void OpenSettingsFromTray()
    {
        if (_closed)
            return;

        ShowFromTray();
        if (!TrayHomeReady)
            return;
        SettingsButton_Click(SettingsButton, new RoutedEventArgs());
    }
    /// <summary>自更新流程用：先卸托盘再关窗，免得窗口被收进托盘而文件仍被占用。</summary>
    internal void CloseForUpdate()
    {
        _closingForExplicitUpdate = true;
        _exitRequested = true;
        StopTrayMemoryTimer();
        _trayMenu?.Dispose();
        _trayMenu = null;
        _tray?.Dispose();
        _tray = null;
        Close();
    }

    private void StartTrayMemoryTimer()
    {
        if (_uiMemoryReleased || _closed)
            return;

        if (_trayMemoryTimer is null)
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            if (queue is null)
                return;

            _trayMemoryTimer = queue.CreateTimer();
            _trayMemoryTimer.IsRepeating = false;
            _trayMemoryTimer.Interval = TrayMemoryReleaseDelay;
            _trayMemoryTimer.Tick += (_, _) => ReleaseUiMemory();
        }

        _trayMemoryTimer.Stop();
        _trayMemoryTimer.Start();
    }

    private void StopTrayMemoryTimer()
    {
        _trayMemoryTimer?.Stop();
    }

    /// <summary>
    /// 收进托盘 <see cref="TrayMemoryReleaseDelay"/> 之后释放界面内存：背景图是整块解码后的
    /// 位图（1440px 宽），加上这一轮 UI 产生的一堆临时对象，一起放掉并让工作集回落。
    /// 重新显示时走一遍配置刷新把背景补回来。
    /// </summary>
    private void ReleaseUiMemory()
    {
        if (_closed || _uiMemoryReleased || AppWindow.IsVisible)
            return;

        _uiMemoryReleased = true;
        // 背景位图是最大的一块，先在 UI 线程放掉；GC.WaitForPendingFinalizers 会泵送 STA/COM 消息，
        // 移出 DispatcherQueueTimer.Tick 所在的 UI 线程执行。
        BackdropImage.Source = null;
        BackdropLayer.Visibility = Visibility.Collapsed;

        _ = Task.Run(() =>
        {
            var process = Process.GetCurrentProcess();
            long before = process.WorkingSet64;

            try
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);

                // GC 放掉的是托管堆，进程工作集里还留着已释放的页；通知系统回收。
                _ = EmptyWorkingSet(process.Handle);
            }
            catch (Exception error)
            {
                Engine.LauncherLog.Write("tray", $"释放界面内存失败：{error.Message}");
            }
            finally
            {
                process.Refresh();
                long after = process.WorkingSet64;
                Engine.LauncherLog.Write("tray",
                    $"收进托盘 {TrayMemoryReleaseDelay.TotalSeconds:0} 秒，释放界面内存：工作集 {Format(before)} → {Format(after)}");
            }
        });
    }

    private void RestoreUiMemory()
    {
        if (!_uiMemoryReleased)
            return;

        _uiMemoryReleased = false;
        BackdropLayer.Visibility = Visibility.Visible;

        // 背景图已经放掉了，走一遍正常的配置刷新把它取回来。
        _ = RefreshConfigurationAsync(_lifetime.Token);
        Engine.LauncherLog.Write("tray", "从托盘恢复窗口，重新加载界面资源");
    }

    private static string Format(long bytes) => $"{bytes / 1024d / 1024d:0.0} MB";

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(nint process);

    private static class TrayForegroundNative
    {
        internal const int SwRestore = 9;
        internal static readonly nint HwndTopMost = -1;
        internal static readonly nint HwndNoTopMost = -2;
        internal const uint SwpNoSize = 0x0001;
        internal const uint SwpNoMove = 0x0002;
        internal const uint SwpShowWindow = 0x0040;

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsIconic(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ShowWindow(nint hwnd, int command);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool BringWindowToTop(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetForegroundWindow(nint hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern nint GetForegroundWindow();

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetWindowPos(
            nint hwnd,
            nint insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags);
    }
}
