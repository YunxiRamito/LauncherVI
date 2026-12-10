using Microsoft.UI.Xaml;

namespace LauncherVI;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            LogCrash("xaml", args.Exception);
        };

        // 0xC000027B (stowed exception) bypasses Application.UnhandledException when the
        // fault happens off the UI thread, so the domain-level hooks are the only place
        // that can record those. They run too late to recover, but the log names the cause.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash("domain", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("task", args.Exception);
        };
    }

    private static void LogCrash(string source, Exception? error)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Engine.LauncherPaths.LogDir);
            string thread = Environment.CurrentManagedThreadId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            System.IO.File.AppendAllText(Engine.LauncherPaths.LogFile,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [crash:{source}] thread={thread} {error}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never mask the original failure.
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Engine.LauncherRuntime.Start();
        bool isProtocol = LauncherProtocol.TryGetRequest(args.Arguments, Environment.GetCommandLineArgs(), out var protocolRequest);
        // 互斥体在每次启动时都要争取，不能只在带协议参数时争：窗口宿主必须是「持有互斥体
        // 的那个进程」，否则普通启动的实例不持有它，后到的 ramirinkovi://account 会误判
        // 没有实例在跑，照样开出第二个主窗口、两套进程内登录态。
        if (!LauncherSingleInstance.TryBecomeOwner())
        {
            // 已有实例持有窗口：把激活交给它。没有协议参数时按「打开窗口」处理，
            // 这样重复双击启动器也只会前置原窗口，不会出现两个主界面。
            var requested = isProtocol ? protocolRequest : LauncherProtocolRequest.Open;
            if (!LauncherSingleInstance.TrySendRequest(requested))
                Engine.LauncherLog.Write("protocol", "已有实例在运行，但激活投递超时。");
            else
                LauncherProtocol.TryReturnToRunningWindow();
            Exit();
            return;
        }

        var window = new MainWindow();
        _window = window;
        string icon = System.IO.Path.Combine(AppContext.BaseDirectory, "assets", "launcher-vi.ico");
        if (System.IO.File.Exists(icon))
            window.AppWindow.SetIcon(icon);
        if (isProtocol)
            window.HandleProtocolRequest(protocolRequest);

        window.Activate();
        window.InitializeTrayIcon();
    }

    /// <summary>The main window's HWND, needed by the file and folder pickers.</summary>
    internal static nint MainWindowHandle()
    {
        if (Current is not App app || app._window is null)
            return IntPtr.Zero;
        return WinRT.Interop.WindowNative.GetWindowHandle(app._window);
    }
}
