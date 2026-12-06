using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

internal sealed class LauncherInfoWindowClient : IDisposable
{
    private const string SessionPrefix = "DafeiyuGo.Info.";
    private readonly object _gate = new();
    private readonly Queue<QueuedNotice> _pending = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _draining;
    private bool _disposed;
    private Process? _activeProcess;

    internal void Show(string title, string detail, string theme, string material, string windowStyle, string accent)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 256 || detail is null || detail.Length > 4096)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;
            _pending.Enqueue(new QueuedNotice(title, detail, theme, material, windowStyle, accent));
            if (_draining)
                return;
            _draining = true;
        }

        _ = Task.Run(DrainAsync);
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            QueuedNotice notice;
            lock (_gate)
            {
                if (_disposed || _pending.Count == 0)
                {
                    _draining = false;
                    return;
                }
                notice = _pending.Dequeue();
            }

            try { await ShowOneAsync(notice, _shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
            catch (Exception error) { Trace.TraceError("Launcher info host failed: {0}", error.Message); }
        }
    }

    private async Task ShowOneAsync(QueuedNotice notice, CancellationToken cancellation)
    {
        // InfoHost 与启动器同目录、共享同一份自包含运行时（以前是 info-host\ 里再带一套，
        // 210 MB 重复）。旧的 info-host\ 布局还留着兼容分支：升级途中两边可能同时存在。
        string baseDirectory = AppContext.BaseDirectory;
        string executable = Path.Combine(baseDirectory, "LauncherVI.InfoHost.exe");
        if (!File.Exists(executable))
            executable = Path.Combine(baseDirectory, "info-host", "LauncherVI.InfoHost.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Launcher info host is missing.", executable);

        string session = SessionPrefix + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(session, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add(session);
        process.StartInfo.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        process.StartInfo.ArgumentList.Add("--theme=" + notice.Theme);
        process.StartInfo.ArgumentList.Add("--material=" + notice.Material);
        process.StartInfo.ArgumentList.Add("--window-style=" + notice.WindowStyle);
        process.StartInfo.ArgumentList.Add("--accent=" + notice.Accent);
        if (!process.Start())
            throw new InvalidOperationException("Launcher info host could not start.");

        lock (_gate)
        {
            if (_disposed)
            {
                TryKill(process);
                return;
            }
            _activeProcess = process;
        }

        try
        {
            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                await pipe.WaitForConnectionAsync(connectTimeout.Token).ConfigureAwait(false);
            }

            var message = new InfoHostMessage("Notice", notice.Title, notice.Detail,
                Guid.NewGuid().ToString("N"), Array.Empty<string>(), true, true, "", true,
                notice.Theme, notice.Material, notice.WindowStyle, notice.Accent);
            using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true))
                await writer.WriteLineAsync(JsonSerializer.Serialize(message)).ConfigureAwait(false);

            using var exitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            exitTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            await process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (!cancellation.IsCancellationRequested)
                throw new TimeoutException("Launcher info host did not close after showing a notification.");
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeProcess, process))
                    _activeProcess = null;
            }
        }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        Process? process;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _pending.Clear();
            process = _activeProcess;
        }

        _shutdown.Cancel();
        if (process is not null)
        {
            TryKill(process);
            try { process.WaitForExit(3000); }
            catch (InvalidOperationException) { }
        }
        _shutdown.Dispose();
    }

    private sealed record QueuedNotice(string Title, string Detail, string Theme, string Material, string WindowStyle, string Accent);
    private sealed record InfoHostMessage(string Command, string Title, string Detail, string NoticeId,
        string[] Buttons, bool IsLocal, bool AutoDismiss, string PublishedAt, bool Muted,
        string Theme, string Material, string WindowStyle, string Accent);
}
