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
        var receipt = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        ProcessStartInfo Probe(string? exe)
        {
            var info = MigrationRestart.CreateHelper(exe);
            info.Environment["RECEIPT"] = receipt;
            // Do not let a polling reader lock the file while the helper is opening it for write.
            // Publish only after the entire reply has been written and the file has been closed.
            info.ArgumentList[^1] = info.ArgumentList[^1].Split("if ($inputPipe")[0] + """
                $pending = $env:RECEIPT + '.pending'
                [IO.File]::WriteAllText($pending, [string]$inputPipe.ReadByte())
                [IO.File]::Move($pending, $env:RECEIPT)
                """;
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
                    if (!File.Exists(receipt)) continue;
                    string result = File.ReadAllText(receipt);
                    File.Delete(receipt);
                    return result == expected;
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
        finally
        {
            File.Delete(receipt);
            File.Delete(receipt + ".pending");
        }
    }
}
