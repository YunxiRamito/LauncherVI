using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace LauncherVI;

/// <summary>
/// 「控制台宿主」分支：镜像控制台由启动器自己的 exe 承担
/// （<c>LauncherVI.exe --console-host &lt;管道名|-> [标题]</c>）。
/// <para>
/// 以前这是个独立的小项目 <c>bootstrap/ConsoleHost</c>，按「框架依赖」发布；而启动器本体是
/// <b>自包含</b>的 —— 自包含布局把 .NET 摊在 app 根目录，没有
/// <c>shared\Microsoft.NETCore.App\8.0.x\</c> 这份共享运行时。于是那个小 exe 一启动就是
/// 「You must install or update .NET to run this application」（退出码 0x80008096），
/// 控制台功能整个不可用。同一个 exe 再起一个进程天然能用自包含运行时、也不用附带第二份 .NET，
/// 所以把那段逻辑原样搬进主程序，那个独立项目退役。
/// </para>
/// <para>
/// 分流必须在 <see cref="Program.Main"/> 的最前面：一个进程只能 <c>Application.Start</c> 一次，
/// 只要碰过 WinUI/XAML 就再回不到纯控制台了。
/// </para>
/// <para>
/// 主程序是 <c>WinExe</c>（图形子系统，从资源管理器起来时没有控制台），所以这里自己
/// <c>AllocConsole</c> 要一个窗口 —— 图形子系统的进程不会因为「父进程没控制台」就自动分配一个。
/// </para>
/// <para>
/// 输入来源用位置参数：第一个是管道名，写 <c>-</c> 表示直接读 stdin（经典控制台窗口时用，
/// 启动器把 stdin 重定向成管道）；第二个可选，是窗口标题。
/// </para>
/// </summary>
internal static class ConsoleHostMode
{
    /// <summary>
    /// 内部开关。自建控制台、cmd 退路和手工调试都用这个拼写。
    /// </summary>
    internal const string Switch = "--console-host";

    /// <summary>
    /// 走 <c>wt.exe</c> 时的等价拼写（不带破折号）。Windows Terminal 会把命令里带 <c>-</c>
    /// 的参数当成它自己的选项吃掉，最后整串被当作可执行文件名（0x800700C1）—— 这也是当初
    /// 那个回显程序只用位置参数的原因，那条约束跟着一起搬过来了。
    /// </summary>
    internal const string TerminalSwitch = "console-host";

    private const int StandardOutputHandle = -11;
    private const uint FileTypeUnknown = 0;
    private static readonly IntPtr InvalidHandle = new(-1);

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>命令行第一个参数是不是控制台宿主开关。</summary>
    internal static bool IsRequest(string[] args) =>
        args.Length > 0 &&
        (string.Equals(args[0], Switch, StringComparison.Ordinal) ||
         string.Equals(args[0], TerminalSwitch, StringComparison.Ordinal));

    /// <summary>
    /// 跑镜像控制台：把启动器转发来的行原样写进本进程的控制台窗口，直到对面关管道。
    /// </summary>
    internal static int Run(string[] args)
    {
        string pipeName = args.Length > 1 ? args[1] : "-";
        string? title = args.Length > 2 && args[2].Length > 0 ? args[2] : null;

        try
        {
            EnsureConsole();

            try
            {
                // 启动器写进来的是 UTF-8，而 Console.In/Out 默认按控制台代码页（中文机器 936）来，
                // 不显式钉住就是乱码。OutputEncoding 顺带把控制台代码页切成 65001，画面才是对的。
                Console.InputEncoding = Utf8;
                Console.OutputEncoding = Utf8;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException
                                              or PlatformNotSupportedException)
            {
                // 没有控制台（调用方把输出重定向走了）就钉不住代码页；照写，别为此整个不起。
            }

            if (!string.IsNullOrEmpty(title))
            {
                try { Console.Title = title; }
                catch (Exception error) when (error is IOException or PlatformNotSupportedException) { }
            }

            using TextReader input = pipeName is "-" or ""
                ? new StreamReader(Console.OpenStandardInput(), Utf8, false, 4096)
                : ConnectPipe(pipeName);

            string? mirrorLog = Environment.GetEnvironmentVariable("LAUNCHER_VI_MIRROR_LOG");
            using var output = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = false };
            while (input.ReadLine() is { } line)
            {
                output.WriteLine(line);
                // 逐行刷：不 flush 的话窗口里会攒够一块缓冲区才更新。
                output.Flush();
                if (!string.IsNullOrEmpty(mirrorLog))
                {
                    try { File.AppendAllText(mirrorLog, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}"); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }

            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
        {
            // 窗口被用户关掉、或管道那头断了，安静退出即可。
            return 1;
        }
    }

    /// <summary>
    /// 没有控制台就自己开一个。已经有控制台（继承来的、或 Windows Terminal 的 ConPTY）
    /// 或者输出已经被重定向到管道/文件时都不动 —— 脚本和自动测试要的是那根管子，不是桌面上的窗。
    /// </summary>
    private static void EnsureConsole()
    {
        if (GetConsoleWindow() != IntPtr.Zero)
            return;

        IntPtr stdout = GetStdHandle(StandardOutputHandle);
        if (stdout != IntPtr.Zero && stdout != InvalidHandle && GetFileType(stdout) != FileTypeUnknown)
            return;

        AllocConsole();
    }

    /// <summary>连启动器那边的管道；连不上就等一会儿（Terminal 起进程比启动器慢）。</summary>
    private static StreamReader ConnectPipe(string pipeName)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.None);
        try
        {
            pipe.Connect(10000);
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            throw;
        }

        // 管道由 StreamReader 一并处置：读到 EOF（启动器那头关了）就结束循环。
        return new StreamReader(pipe, Utf8, false, 4096);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();
}
