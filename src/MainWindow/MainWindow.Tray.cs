using System;
using System.IO;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherTrayIcon? _tray;
    private bool _exitRequested;
    private bool _trayHintShown;

    /// <summary>
    /// 建托盘图标并接管“关闭窗口”。<see cref="_exitRequested"/> 为 false 时点 X 只是收起来，
    /// 真正退出走托盘菜单的「退出程序」，否则自更新那种“先关窗口再换文件”的流程会被卡住。
    /// </summary>
    internal void InitializeTrayIcon()
    {
        if (_tray is not null)
            return;

        string icon = Path.Combine(AppContext.BaseDirectory, "assets", "launcher-vi.ico");
        try
        {
            _tray = new LauncherTrayIcon(icon, "Launcher VI", ShowFromTray, HideToTray, ExitFromTray);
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
        if (_exitRequested || _tray is null)
            return;

        // 关机/注销时不能把关闭拦成“收进托盘”，否则系统会被这个进程拖住。
        if (Environment.HasShutdownStarted)
            return;

        args.Cancel = true;
        HideToTray();
    }

    private void Window_TrayClosed(object sender, WindowEventArgs args)
    {
        AppWindow.Closing -= Window_Closing;
        Closed -= Window_TrayClosed;
        _tray?.Dispose();
        _tray = null;
    }

    internal void HideToTray()
    {
        if (_closed)
            return;

        AppWindow.Hide();

        if (!_trayHintShown)
        {
            _trayHintShown = true;
            _tray?.Notify("Launcher VI 还在运行", "点托盘图标可以再打开窗口，右键菜单里能退出。");
        }
    }

    internal void ShowFromTray()
    {
        if (_closed)
            return;

        AppWindow.Show(activateWindow: true);
        if (!AppWindow.IsVisible)
            AppWindow.Show();
        Activate();

        // 隐藏期间系统可能把窗口挪到不可见区域，这里顺手拉回主屏可见处。
        if (AppWindow.Position.X < -32000 || AppWindow.Position.Y < -32000)
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            AppWindow.Move(new Windows.Graphics.PointInt32(area.WorkArea.X + 80, area.WorkArea.Y + 80));
        }
    }

    internal void ExitFromTray()
    {
        _exitRequested = true;
        _tray?.Dispose();
        _tray = null;
        Close();
    }

    /// <summary>自更新流程用：先卸托盘再关窗，免得窗口被收进托盘而文件仍被占用。</summary>
    internal void CloseForUpdate()
    {
        _exitRequested = true;
        _tray?.Dispose();
        _tray = null;
        Close();
    }
}
