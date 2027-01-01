using System.ComponentModel;
using System.Text.Json;
using LauncherVI.Engine;

internal static class MemoryCleanupChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var settings = JsonSerializer.Deserialize<LaunchSettings>("{}")!;
        var enabled = JsonSerializer.Deserialize<LaunchSettings>("""{"CleanMemoryBeforeGame":true}""")!;
        var disabled = JsonSerializer.Deserialize<LaunchSettings>("""{"CleanMemoryBeforeGame":false}""")!;
        check(settings.MemoryCleanup == MemoryCleanupMode.LowMemory && enabled.MemoryCleanup == settings.MemoryCleanup,
            "A new or previously enabled setting cleans only under physical memory pressure");
        check(disabled.MemoryCleanup == MemoryCleanupMode.Off, "The old off switch stays off");
        foreach (var mode in new[] { MemoryCleanupMode.Always, MemoryCleanupMode.Off, MemoryCleanupMode.LowMemory })
        {
            settings.MemoryCleanup = mode;
            var persisted = JsonSerializer.Deserialize<LaunchSettings>(JsonSerializer.Serialize(settings))!;
            check(persisted.MemoryCleanup == mode &&
                persisted.CleanMemoryBeforeGame == (mode != MemoryCleanupMode.Off) &&
                persisted.CleanMemoryEveryLaunch == (mode == MemoryCleanupMode.Always),
                $"Legacy switch and explicit opt-in round trip for {mode}");
        }
        check(JsonSerializer.Deserialize<LaunchSettings>(
            """{"CleanMemoryEveryLaunch":true,"CleanMemoryBeforeGame":false}""")!.MemoryCleanup == MemoryCleanupMode.Off,
            "An explicit disable wins over a stale opt-in");

        var ui = JsonSerializer.Deserialize<UiSettings>("{}")!;
        check(ui.LogMode, "Log mode remains enabled by default");
        ui.LogMode = false;
        check(!JsonSerializer.Deserialize<UiSettings>(JsonSerializer.Serialize(ui))!.LogMode,
            "The existing UI log mode preference survives a settings round trip");

        int requests = 0, stages = 0;
        Task<int> Start(CancellationToken _) { requests++; return Task.FromResult(0); }
        const ulong GiB = 1UL << 30;
        var threshold = new SystemMemoryHeadroom(16 * GiB, 2560UL << 20, 24 * GiB, 10 * GiB);
        var low = threshold with { AvailablePhysicalBytes = threshold.AvailablePhysicalBytes - 1 };
        int reads = 0;
        SystemMemoryHeadroom? ReadLow() { reads++; return low; }
        check(await LauncherMemoryCleanup.BeforeGameAsync(disabled.MemoryCleanup, default, Start, () => stages++, ReadLow)
            == MemoryCleanupResult.Disabled && requests == 0 && stages == 0 && reads == 0,
            "Disabled never probes memory, shows cleanup or elevates");
        foreach (var sample in new SystemMemoryHeadroom?[]
        {
            null, new(0, 0, 0, 0), new(1, 2, 0, 0), threshold, threshold with { AvailablePhysicalBytes = 8 * GiB },
            threshold with { AvailablePageFileBytes = 0 }
        })
        {
            check(await LauncherMemoryCleanup.BeforeGameAsync(enabled.MemoryCleanup, default, Start, () => stages++, () => sample)
                == MemoryCleanupResult.Skipped && requests == 0 && stages == 0,
                "Missing or invalid physical memory, sufficient RAM and low commit alone cannot trigger elevation");
        }
        check(await LauncherMemoryCleanup.BeforeGameAsync(enabled.MemoryCleanup, default, Start, () => stages++,
                () => throw new IOException()) == MemoryCleanupResult.Skipped && requests == 0 && stages == 0,
            "A failed probe skips optional cleanup");
        check(await LauncherMemoryCleanup.BeforeGameAsync(enabled.MemoryCleanup, default, Start, () => stages++, ReadLow)
            == MemoryCleanupResult.Completed && requests == 1 && stages == 1 && reads == 1,
            "One byte below 2.5 GiB requests one helper");
        requests = stages = 0;
        for (int launch = 1; launch <= 2; launch++)
        {
            check(await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, default, Start, () => stages++, ReadLow)
                == MemoryCleanupResult.Completed && requests == launch && stages == launch && reads == 1,
                "The explicit always mode requests one cleanup per launch");
        }
        check(await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, default, _ => Task.FromResult(1))
            == MemoryCleanupResult.Unavailable, "An unsupported OS operation is nonfatal");
        check(await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, default, _ => throw new Win32Exception(1223))
            == MemoryCleanupResult.Declined, "Declining UAC is nonfatal");
        check(await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, default, _ => throw new TimeoutException())
            == MemoryCleanupResult.TimedOut, "Timeout is nonfatal");
        check(await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, default, _ => throw new InvalidOperationException())
            == MemoryCleanupResult.Unavailable, "An unavailable helper is nonfatal");
        using var atStage = new CancellationTokenSource();
        bool requested = false;
        try
        {
            await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, atStage.Token, _ =>
            {
                requested = true;
                return Task.FromResult(0);
            }, atStage.Cancel);
            check(false, "Stop on entering cleanup cancels launch");
        }
        catch (OperationCanceledException) { check(!requested, "Stop on entering cleanup prevents elevation"); }
        using var cancel = new CancellationTokenSource();
        try
        {
            await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, cancel.Token, _ =>
            {
                cancel.Cancel();
                return Task.FromResult(0);
            });
            check(false, "Stop while prompting must cancel game startup");
        }
        catch (OperationCanceledException) { check(true, "Stop respected"); }
        try
        {
            await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, cancel.Token, Start);
            check(false, "Pre-cancelled launch must stop");
        }
        catch (OperationCanceledException) { check(requests == 2, "Cancelled launch never elevates"); }
        if (!OperatingSystem.IsWindows()) return;
        string ticket = Guid.NewGuid().ToString("N");
        string[] args = [LauncherMemoryCleanup.Switch, ticket];
        int purges = 0;
        bool Purge() { purges++; return true; }
        check(LauncherMemoryCleanup.RunHelper(args, Purge) != 0 && purges == 0, "No orphan requests");
        using var gate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LauncherVI.Memory." + ticket);
        check(LauncherMemoryCleanup.RunHelper(args, Purge) != 0 && purges == 0, "Late consent cannot run after cancellation");
        gate.Set();
        check(LauncherMemoryCleanup.RunHelper([.. args, "extra"], Purge) != 0 && purges == 0, "No other arguments");
        check(await LauncherMemoryCleanup.BeforeGameAsync(MemoryCleanupMode.Always, default,
            _ => Task.FromResult(LauncherMemoryCleanup.RunHelper(args, Purge)))
            == MemoryCleanupResult.Completed && purges == 1, "An authorized ticket always runs the requested operation");
        check(LauncherMemoryCleanup.RunHelper(args, Purge) != 0 && purges == 1, "No replay");

        var commands = new List<int>();
        check(LauncherMemoryCleanup.RunMemoryListCommands(cmd => { commands.Add(cmd); return 0; })
            && commands.SequenceEqual([2, 4]),
            "Trims working sets (2) then purges full standby list (4)");
        commands.Clear();
        check(!LauncherMemoryCleanup.RunMemoryListCommands(cmd => { commands.Add(cmd); return cmd == LauncherMemoryCleanup.CommandTrimWorkingSets ? unchecked((int)0xC0000022) : 0; })
            && commands.Count == 2,
            "Still attempts standby purge if trim fails, and reports failure");

        // Memory headroom warnings are independent of the cleanup policy.
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(threshold) == MemoryHeadroomLevel.Healthy &&
            LauncherMemoryCleanup.EvaluateMemoryHeadroom(threshold with { AvailablePhysicalBytes = threshold.AvailablePhysicalBytes - 1 }) == MemoryHeadroomLevel.Low,
            "The 2.5 GiB boundary still applies to low physical memory warnings");
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(null) == MemoryHeadroomLevel.Healthy,
            "Null headroom sample stays non-alarming");
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(new SystemMemoryHeadroom(0, 0, 0, 0)) == MemoryHeadroomLevel.Healthy,
            "Zero-total headroom sample stays non-alarming");
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(new SystemMemoryHeadroom(16 * GiB, 8 * GiB, 24 * GiB, 10 * GiB))
            == MemoryHeadroomLevel.Healthy, "Ample physical RAM and commit memory is Healthy");
        var issue182 = new SystemMemoryHeadroom(16 * GiB, (ulong)(1.5 * GiB), 24 * GiB, 6 * GiB);
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(issue182) == MemoryHeadroomLevel.Low
            && issue182.TightestBytes == (ulong)(1.5 * GiB),
            "1.5 GiB free physical RAM triggers Low headroom warning");
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(new SystemMemoryHeadroom(16 * GiB, 6 * GiB, 20 * GiB, 3 * GiB))
            == MemoryHeadroomLevel.Low, "3 GiB free commit memory triggers Low headroom warning");
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(new SystemMemoryHeadroom(16 * GiB, (ulong)(0.8 * GiB), 24 * GiB, 8 * GiB))
            == MemoryHeadroomLevel.Critical, "Sub-1 GiB physical RAM triggers Critical headroom warning");
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(new SystemMemoryHeadroom(16 * GiB, 6 * GiB, 20 * GiB, (ulong)(1.5 * GiB)))
            == MemoryHeadroomLevel.Critical, "Sub-2 GiB commit memory triggers Critical headroom warning");
        check(LauncherMemoryCleanup.EvaluateMemoryHeadroom(new SystemMemoryHeadroom(16 * GiB, 6 * GiB, 0, 0))
            == MemoryHeadroomLevel.Healthy, "Missing commit metric does not false-alarm when physical RAM is healthy");
        check(LauncherMemoryCleanup.FormatGiB((ulong)(1.5 * GiB)) == "1.5", "FormatGiB uses invariant one-decimal formatting");
    }
}
