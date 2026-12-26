using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>
/// 日志模式的「镜像控制台」。
/// <para>
/// 子进程的 stdout/stderr 必须重定向，启动器才能解析着色器/游戏自己的进度行；
/// 一旦重定向，子进程自己就没有控制台窗口可看。所以这里另起一个带控制台窗口的进程，
/// 把启动器读到的每一行原样转发过去 —— 窗口里能实时看到输出，启动器那边的进度解析也不受影响。
/// </para>
/// <para>
/// 优先让 Windows Terminal 承载：<c>wt.exe</c> 不会把启动器的管道句柄透传给子进程，
/// 所以那条路改用命名管道，由回显程序主动连过来。没有 wt 时才退回
/// 「直接给回显程序一个经典控制台窗口 + stdin 重定向」，再不行退回 cmd 的 findstr。
/// </para>
/// <para>
/// 回显程序就是<b>启动器自己</b>（<c>LauncherVI.exe --console-host …</c>，见
/// <see cref="LauncherVI.ConsoleHostMode"/>）。以前它是独立的小 exe、按框架依赖发布，
/// 而这里是自包含布局 —— 那个小 exe 找不到 <c>shared\Microsoft.NETCore.App\8.0.x\</c>，
/// 一启动就弹「You must install or update .NET」（0x80008096）。同一个 exe 再起一个进程
/// 天然能用这份自包含运行时，也省掉发布产物里的第二份 .NET。
/// </para>
/// <para>
/// 光看 <c>wt.exe</c> 在不在、能不能拉起来是不够的：Windows Terminal 自己起不来子进程时
/// （例如系统升级后 ConPTY 失配）进程照样创建成功，只是永远不连管道、桌面上多一个报错窗口。
/// 所以管道连不上就按「Terminal 不可用」处理：关掉那个窗口，退回自建控制台。
/// </para>
/// <para>
/// 独立进程还有个好处：用户关掉那个窗口只会结束镜像进程，启动器本身不会被带走。
/// </para>
/// </summary>
internal sealed class LauncherConsoleMirror : IDisposable
{
    private const int PendingLineLimit = 5000;

    /// <summary>Terminal 从拉起窗口到回显程序连上管道的时间上限；超时按不可用处理。</summary>
    private const int TerminalConnectSeconds = 5;

    /// <summary>
    /// 回显程序 = 本进程的 exe。自包含布局里它一定在（用的就是同一份运行时），
    /// 所以「回显程序缺失」这条退路现在只剩 cmd 那一层。
    /// </summary>
    private static string HostPath => Environment.ProcessPath
                                      ?? Path.Combine(AppContext.BaseDirectory, "LauncherVI.exe");

    private readonly object _gate = new();
    private readonly Queue<string> _pending = new();
    private string _title = string.Empty;
    private Process? _process;
    private StreamWriter? _sink;
    private NamedPipeServerStream? _pipe;
    private bool _closed;
    private int _disposeStarted;
    private bool Disposing => Volatile.Read(ref _disposeStarted) != 0;
    private int _terminalAbandoned;
    private int _consoleLost;

    private LauncherConsoleMirror() { }

    /// <summary>
    /// 镜像控制台没了（窗口被用户关掉、宿主进程退出、管道断开）。
    /// <para>
    /// <b>这个事件不是「结束游戏」的信号。</b> 控制台只是观察窗口，不是游戏的生命线：
    /// 老版本在 <c>LauncherExe</c> 里把它接成「结束子进程」，于是控制台宿主要是一起不来
    /// （以前那个按框架依赖发布的小 ConsoleHost 在自包含布局里必然起不来），
    /// 游戏就被我们自己杀掉，用户侧只看到 <c>exit -1</c>。
    /// 现在这里只负责「停镜像 + 记一条 info」，游戏继续跑；
    /// 只有明确选择「强行停止」才会调用 MainWindow.KillTrackedPortProcesses。
    /// </para>
    /// </summary>
    internal event Action? ConsoleClosed;

    /// <summary>启动镜像控制台；拿不到就返回 null（调用方按「没有窗口」继续跑）。</summary>
    internal static LauncherConsoleMirror? Start(string title)
    {
        var mirror = new LauncherConsoleMirror { _title = title };
        if (mirror.TryStartInTerminal(title) || mirror.TryStartWithOwnConsole(title) || mirror.TryStartWithCmd(title))
            return mirror;

        mirror.Dispose();
        return null;
    }

    /// <summary>Windows Terminal 承载：命名管道 + wt.exe 起回显程序。</summary>
    private bool TryStartInTerminal(string title)
    {
        string host = HostPath;
        string? terminal = LauncherProcess.SystemTool("wt.exe") ??
                           Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                               "Microsoft", "WindowsApps", "wt.exe");
        if (!File.Exists(host) || !File.Exists(terminal))
            return false;

        try
        {
            string pipeName = "LauncherVI.Mirror." + Guid.NewGuid().ToString("N");
            _pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            var info = new ProcessStartInfo(terminal)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // -w -1：开一个新窗口，别塞进用户已经开着的 Terminal 窗口里。
            // 回显程序只收位置参数（管道名）——带破折号的会被 wt 当自己的选项吃掉，
            // 所以开关在这条路上用 ConsoleHostMode.TerminalSwitch 这个无破折号拼写。
            foreach (string argument in new[]
                     { "-w", "-1", "nt", "--title", title, host, ConsoleHostMode.TerminalSwitch, pipeName })
                info.ArgumentList.Add(argument);

            _process = Process.Start(info);
            if (_process is null)
                return false;

            // 注意：这条路上**不能**盯 wt.exe 的退出。wt.exe 只是个客户端，把命令交给
            // 已经在跑的 Windows Terminal 之后自己就退出了 —— 盯它等于开窗即「控制台已关闭」。
            // 真正的宿主是 Terminal 里的子进程，只能靠管道（写入失败 / 连不上）发现它没了。

            // Terminal 起进程比启动器慢，连接放到后台等；期间到达的行先排队。
            _ = AcceptPipeAsync(_pipe);
            return true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException
                                          or IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            LauncherLog.Write("theme", $"用 Windows Terminal 开镜像控制台失败：{error.Message}");
            return false;
        }
        finally
        {
            if (_process is null)
            {
                try { _pipe?.Dispose(); } catch (IOException) { }
                _pipe = null;
            }
        }
    }

    private async Task AcceptPipeAsync(NamedPipeServerStream pipe)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TerminalConnectSeconds));
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            AttachSink(new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = false });
        }
        catch (ArgumentException) when (Disposing)
        {
            // The pipe closed between connection and StreamWriter construction.
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
            FallbackFromTerminal();
        }
    }

    /// <summary>接上输出端，并把等管道期间攒下的行补写过去。</summary>
    private void AttachSink(StreamWriter writer)
    {
        lock (_gate)
        {
            if (Disposing || _closed || _sink is not null)
            {
                try { writer.Dispose(); } catch (Exception) { }
                return;
            }
            _sink = writer;
            try
            {
                while (_pending.Count > 0)
                    writer.WriteLine(_pending.Dequeue());
                writer.Flush();
                return;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
            {
                _closed = true;
                _pending.Clear();
            }
        }
        NotifyConsoleLost("管道断开");
    }

    /// <summary>
    /// Terminal 没把管道接上（进程在、子进程起不来）：关掉那个窗口，退回自建控制台。
    /// 只在第一条管道超时时做一次，避免和正常收尾抢同一个 <see cref="_process"/>。
    /// </summary>
    private void FallbackFromTerminal()
    {
        if (Interlocked.Exchange(ref _terminalAbandoned, 1) != 0)
            return;

        Process? terminal;
        NamedPipeServerStream? pipe;
        lock (_gate)
        {
            if (Disposing || _closed || _sink is not null)
                return;
            terminal = _process;
            _process = null;
            pipe = _pipe;
            _pipe = null;
        }

        try
        {
            if (terminal is { HasExited: false })
                terminal.Kill(true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException)
        {
        }
        terminal?.Dispose();

        try { pipe?.Dispose(); } catch (Exception) { }
        lock (_gate)
        {
            // Dispose may have won while the failed Terminal client was being reaped.
            if (Disposing || _closed) return;
            LauncherLog.Write("theme", "Windows Terminal 用不了，改用启动器自带的控制台窗口");
            if (TryStartWithOwnConsole(_title) || TryStartWithCmd(_title)) return;
        }
        NotifyConsoleLost("控制台启动失败");
    }

    /// <summary>退路一：给回显程序一个经典控制台窗口，stdin 重定向。</summary>
    private bool TryStartWithOwnConsole(string title)
    {
        string host = HostPath;
        if (!File.Exists(host))
            return false;

        // 位置参数：开关、管道名（"-" = 读 stdin）、窗口标题。
        // 回显程序是 WinExe，没有现成控制台，它自己 AllocConsole 开窗口（见 ConsoleHostMode）。
        return TryStartWithStandardInput(host, [ConsoleHostMode.Switch, "-", title]);
    }

    /// <summary>退路二：cmd 内置的 findstr 原样转发（可能不是逐行实时，但窗口在）。</summary>
    private bool TryStartWithCmd(string title)
    {
        string? cmd = LauncherProcess.SystemTool("cmd.exe");
        if (cmd is null)
            return false;

        _ = title;
        return TryStartWithStandardInput(cmd, ["/c", "chcp 65001>nul & findstr \".*\""]);
    }

    private bool TryStartWithStandardInput(string fileName, string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                // false = 给它自己一个控制台窗口；stdout/stderr 不重定向，输出才看得见。
                CreateNoWindow = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                StandardInputEncoding = new UTF8Encoding(false),
            };
            foreach (string argument in arguments)
                info.ArgumentList.Add(argument);

            Process? process = Process.Start(info);
            if (process is null)
                return false;

            _process = process;
            WatchHost(process);
            AttachSink(process.StandardInput);
            return true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException
                                          or IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            _process?.Dispose();
            _process = null;
            LauncherLog.Write("theme", $"镜像控制台 {Path.GetFileName(fileName)} 起不来：{error.Message}");
            return false;
        }
    }

    /// <summary>把一行转发到镜像窗口；窗口没了（见 <see cref="ConsoleClosed"/>）之后静默放弃。</summary>
    internal void Write(string line)
    {
        bool lost = false;
        lock (_gate)
        {
            if (Disposing || _closed)
                return;
            try
            {
                if (_sink is null)
                {
                    // 管道还没连上：先攒着，连上后一次补写。
                    if (_pending.Count < PendingLineLimit)
                        _pending.Enqueue(line);
                    return;
                }

                _sink.WriteLine(line);
                _sink.Flush();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException
                                              or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                // 管道那头断了（窗口被关、宿主没了）：只停镜像，别去动子进程。
                _closed = true;
                lost = true;
            }
        }

        if (lost)
            NotifyConsoleLost("管道断开");
    }

    /// <summary>
    /// 控制台没了：停镜像、记一条 info，然后通知 <see cref="ConsoleClosed"/>。
    /// 只做一次（<see cref="_consoleLost"/> 保证），正常收尾（<see cref="Disposing"/>）
    /// 时一声不响 —— 那时候的「宿主退出」是我们自己关管道造成的。
    /// </summary>
    private void NotifyConsoleLost(string reason)
    {
        if (Interlocked.Exchange(ref _consoleLost, 1) != 0)
            return;

        lock (_gate)
        {
            if (Disposing)
                return;
            _closed = true;
            _pending.Clear();
            try { _sink?.Dispose(); } catch (Exception) { }
            _sink = null;
        }

        LauncherLog.Write("launch", $"控制台已关闭，日志继续写入文件（{reason}）");
        ConsoleClosed?.Invoke();
    }

    /// <summary>
    /// 盯住镜像宿主进程：它退出就说明窗口没了。不是当前那个宿主的退出事件（
    /// Terminal 那条路上我们自己把窗口关掉、换成自建控制台）一律忽略。
    /// </summary>
    private void WatchHost(Process process)
    {
        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) =>
            {
                bool current;
                lock (_gate)
                    current = !Disposing && !_closed && ReferenceEquals(_process, process);
                if (current)
                    NotifyConsoleLost("控制台宿主已退出");
            };
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException)
        {
            // 挂不上就算了：写入失败那条路还会兜住。
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        // A connected Terminal may stop reading while a writer holds _gate. Interrupt
        // pending pipe I/O before waiting for that writer, and suppress timeout fallback.
        try { Volatile.Read(ref _pipe)?.Dispose(); } catch (IOException) { }

        Process? process;
        bool terminal;
        lock (_gate)
        {
            _closed = true;
            process = _process;
            terminal = _pipe is not null;
            _process = null;
            _pending.Clear();
            try { _sink?.Dispose(); } catch (Exception) { }
            _sink = null;
            _pipe = null;
        }

        if (process is null) return;
        try
        {
            // Closing the pipe signals EOF. Never terminate a shared Windows Terminal process.
            if (!terminal && !process.WaitForExit(1500))
                process.Kill(true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException or AggregateException) { }
        finally { process.Dispose(); }
    }
}
