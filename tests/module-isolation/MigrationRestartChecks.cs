using System.Diagnostics;
using LauncherVI.Ai;
using Result = LauncherVI.Ai.MigrationRestart.Result;

internal static class MigrationRestartChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var restart = new MigrationRestart();
        static bool No() => false;
        check(await restart.RunAsync(() => true, No, default) == Result.Busy, "restart blocked while busy");
        check(await restart.RunAsync(No, No, default, _ => MigrationRestart.CreateHelper(null)) == Result.Failed,
            "missing launcher keeps window");
        check(await restart.RunAsync(No, No, default, _ => new ProcessStartInfo(Guid.NewGuid().ToString())) == Result.Failed,
            "missing helper keeps window");
        if (!OperatingSystem.IsWindows()) return;
        var receipt = Path.GetTempFileName();
        ProcessStartInfo Probe(string? exe)
        {
            var info = MigrationRestart.CreateHelper(exe);
            info.Environment["RECEIPT"] = receipt;
            info.ArgumentList[^1] = info.ArgumentList[^1].Split("if ($inputPipe")[0] +
                "[IO.File]::WriteAllText($env:RECEIPT, [string]$inputPipe.ReadByte())";
            return info;
        }
        async Task<bool> Received(string expected)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (true)
            {
                await Task.Delay(30, deadline.Token);
                try
                {
                    if (File.ReadAllText(receipt) != expected) continue;
                    File.WriteAllText(receipt, "");
                    return true;
                }
                catch (IOException) { }
            }
        }
        try
        {
            int calls = 0;
            var first = restart.RunAsync(() => ++calls > 1, No, default, Probe);
            check(await restart.RunAsync(No, No, default, Probe) == Result.Ignored, "restart rejects duplicate");
            check(await first == Result.Busy && await Received("-1"), "new work aborts restart and closes pipe");
            using var cts = new CancellationTokenSource();
            check(await restart.RunAsync(No, No, cts.Token, exe => { cts.Cancel(); return Probe(exe); }) == Result.Ignored,
                "cancelled restart prevents handoff");
            calls = 0;
            check(await restart.RunAsync(No, () => ++calls > 1, default, Probe) == Result.Ignored && await Received("-1"),
                "closing window aborts restart");
            check(await restart.RunAsync(No, No, default, Probe) == Result.Ready && await Received("1"),
                "restart retry commits once");
        }
        finally { File.Delete(receipt); }
    }
}
