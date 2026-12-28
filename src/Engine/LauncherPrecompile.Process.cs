using System.Diagnostics;

namespace LauncherVI.Engine;

internal static partial class LauncherPrecompile
{
    internal static async Task RunProcessAsync(LauncherJob job, Process process,
        Action<string?> onLine, CancellationToken cancellation)
    {
        // 手动预编译的页面令牌与全局任务取消是两个独立来源。
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.Token, cancellation);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        var gate = new object();
        bool closed = false;
        void Receive(object sender, DataReceivedEventArgs args)
        {
            // stdout、stderr 可同时到达，共用的错误列表、管线峰值和进度必须串行更新。
            lock (gate)
            {
                if (!closed && !token.IsCancellationRequested && args.Data is not null)
                    onLine(args.Data);
            }
        }

        process.OutputDataReceived += Receive;
        process.ErrorDataReceived += Receive;
        job.Attach(process);
        bool started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            started = process.Start();
            token.ThrowIfCancellationRequested();
            // 端口看到 EOF 后走非交互分支。
            try { process.StandardInput.Close(); }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException)
            {
                LauncherLog.Write("precompile", $"关闭预编译标准输入失败：{error.Message}");
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await LauncherProcess.WaitForExitOffThreadAsync(process, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            if (started)
                LauncherJob.KillTree(process);
            throw;
        }
        finally
        {
            // 取消不会等待两个读取器结束。退出前等当前回调完成，丢弃迟到的行。
            lock (gate)
                closed = true;
            process.OutputDataReceived -= Receive;
            process.ErrorDataReceived -= Receive;
            job.Detach(process);
        }
    }
}
