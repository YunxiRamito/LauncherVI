using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI.Engine;

internal static partial class LauncherPrecompile
{
    // Only a compiler gets a private job. A game or script may intentionally leave
    // independent helpers running, so never attach one from the game launch path.
    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateCompilerJob(nint attributes, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    internal static async Task RunProcessAsync(LauncherJob job, Process process,
        Action<string?> onLine, CancellationToken cancellation)
    {
        // A task-centre cancellation and the owning launch job are independent.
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

        using var children = OperatingSystem.IsWindows() ? CreateCompilerJob(0, 0) : null;
        process.OutputDataReceived += Receive;
        process.ErrorDataReceived += Receive;
        job.Attach(process);
        bool started = false;
        try
        {
            token.ThrowIfCancellationRequested();
            started = process.Start();
            // A wrapper can exit before cancellation. Once assigned, its descendants
            // remain addressable by this handle even when Kill(entireProcessTree) cannot run.
            if (started && children is not null && (children.IsInvalid ||
                !AssignProcessToJobObject(children, process.SafeHandle)))
                LauncherLog.Write("precompile", $"无法跟踪预编译子进程，将按进程树取消（{Marshal.GetLastWin32Error()}）");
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
            if (children is { IsInvalid: false })
                TerminateJobObject(children, 1);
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
