using LauncherVI.Engine;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace LauncherVI.Ai;

internal sealed class MigrationRestart
{
    internal enum Result { Ignored, Busy, Failed, Ready }
    private int _pending;

    internal async Task<Result> RunAsync(Func<bool> busy, Func<bool> closing, CancellationToken token,
        Func<string?, ProcessStartInfo>? create = null)
    {
        if (Interlocked.Exchange(ref _pending, 1) != 0) return Result.Ignored;
        try
        {
            if (token.IsCancellationRequested || closing()) return Result.Ignored;
            if (busy()) return Result.Busy;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var helper = await Task.Run(() =>
            {
                var info = (create ?? CreateHelper)(Environment.ProcessPath);
                timeout.Token.ThrowIfCancellationRequested();
                return Process.Start(info) ?? throw new IOException("Restart helper unavailable");
            }, timeout.Token);
            using var output = helper.StandardOutput;
            using var input = helper.StandardInput;
            if (await output.ReadLineAsync(timeout.Token) != "ready") return Result.Failed;
            if (token.IsCancellationRequested || closing()) return Result.Ignored;
            if (busy()) return Result.Busy;
            if (helper.HasExited || timeout.IsCancellationRequested) return Result.Failed;
            // One byte in an empty pipe commits the restart. Closing it without a byte aborts.
            input.BaseStream.WriteByte(1);
            input.BaseStream.Flush();
            return Result.Ready;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Result.Ignored; }
        catch (Exception error)
        {
            LauncherLog.Write("ai", $"Failed to schedule launcher relaunch: {error.GetType().Name}");
            return Result.Failed;
        }
        finally { Volatile.Write(ref _pending, 0); }
    }

    internal static ProcessStartInfo CreateHelper(string? path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Launcher executable unavailable");
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        info.Environment["LAUNCHER_VI_RELAUNCH_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        info.Environment["LAUNCHER_VI_RELAUNCH_EXE"] = path;
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add("""
            $ErrorActionPreference = 'Stop'
            $owner = Get-Process -Id ([int]$env:LAUNCHER_VI_RELAUNCH_PID)
            $inputPipe = [Console]::OpenStandardInput()
            [Console]::WriteLine('ready')
            if ($inputPipe.ReadByte() -eq 1 -and $owner.WaitForExit(10000)) {
                Start-Process -FilePath $env:LAUNCHER_VI_RELAUNCH_EXE
            }
            """);
        return info;
    }
}
