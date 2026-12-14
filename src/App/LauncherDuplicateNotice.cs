using System.Globalization;
using System.Runtime.InteropServices;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// 第二个启动器实例的说明框。
///
/// 走到这里时 WinUI 还没初始化（连窗口都没建），所以用最朴素的 Win32 MessageBox：
/// 先把「已经有一个在跑、请去托盘找它」说清楚，再让这个进程安静退出。
/// 文案走内嵌词表，四种界面语言都覆盖；词表读不到时退回中英双语兜底。
/// </summary>
internal static class LauncherDuplicateNotice
{
    private const uint MbOk = 0x00000000;
    private const uint MbIconInformation = 0x00000040;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopmost = 0x00040000;

    /// <param name="forwarded">
    /// true = 已经把「打开窗口」的请求送到了正在运行的实例（它应该会从托盘恢复到前台）；
    /// false = 管道投递超时，只能让用户自己去托盘找。
    /// </param>
    internal static void Show(bool forwarded)
    {
        string title;
        string body;
        try
        {
            var text = new LauncherText(CultureInfo.CurrentUICulture, LauncherRuntime.Settings.Ui.Language);
            title = text.Get("singleInstanceTitle");
            body = text.Get(forwarded ? "singleInstanceBodyForwarded" : "singleInstanceBodyUnreachable");
        }
        catch (Exception error)
        {
            // 词表加载失败不能拦住「说明后退出」这件事。
            LauncherLog.Write("app", $"第二个实例提示文案加载失败：{error.GetType().Name}: {error.Message}");
            title = "Launcher VI";
            body = "Launcher VI 已在运行，请从系统托盘的 Launcher VI 图标打开。\n"
                   + "Launcher VI is already running. Open it from the system tray icon.";
        }

        try
        {
            _ = MessageBoxW(IntPtr.Zero, body, title, MbOk | MbIconInformation | MbSetForeground | MbTopmost);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            LauncherLog.Write("app", $"第二个实例提示框无法显示：{error.Message}");
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);
}
