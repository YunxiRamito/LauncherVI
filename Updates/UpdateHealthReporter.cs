using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LauncherVI.Updates;

public static class UpdateHealthReporter
{
    public static async Task<bool> ReportIfRequestedAsync(string[] commandLineArguments, CancellationToken cancellationToken = default)
    {
        if (commandLineArguments.Length == 0 || commandLineArguments[0] != "--launchervi-health-v1") return false;
        if (commandLineArguments.Length != 4 || !System.Text.RegularExpressions.Regex.IsMatch(commandLineArguments[1], @"\ALauncherVI-[a-f0-9]{32}\z")
            || !System.Text.RegularExpressions.Regex.IsMatch(commandLineArguments[2], @"\A[a-f0-9]{64}\z") || !UpdateVersion.IsValid(commandLineArguments[3]))
            throw new ArgumentException("Invalid Launcher VI update-health arguments.");

        // 全部使用 ConfigureAwait(false) 脱离 WinUI UI 线程执行：避免启动阶段
        // WebView2 / 主题动画 / 插件加载占满 DispatcherQueue 时，把健康握手拖超时。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await using var pipe = new NamedPipeClientStream(".", commandLineArguments[1], PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);

        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol = 1,
            nonce = commandLineArguments[2],
            version = commandLineArguments[3],
            processId = Environment.ProcessId,
        });
        byte[] payload = new byte[body.Length + 1];
        Buffer.BlockCopy(body, 0, payload, 0, body.Length);
        payload[body.Length] = (byte)'\n';

        await pipe.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
        await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);

        byte[] response = new byte[16];
        int length = 0;
        while (length < response.Length)
        {
            int count = await pipe.ReadAsync(response.AsMemory(length), timeout.Token).ConfigureAwait(false);
            if (count == 0)
                return false;
            int newline = Array.IndexOf(response, (byte)'\n', length, count);
            if (newline >= 0)
                return Encoding.ASCII.GetString(response, 0, newline + 1) == "READY\n";
            length += count;
        }
        return false;
    }
}
