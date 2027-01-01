using System.ComponentModel;
using System.Text.Json;
using LauncherVI.Engine;

internal static class MemoryCleanupChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var settings = JsonSerializer.Deserialize<LaunchSettings>("{}")!;
        check(settings.CleanMemoryBeforeGame, "Existing settings default to enabled");
        settings.CleanMemoryBeforeGame = false;
        check(!JsonSerializer.Deserialize<LaunchSettings>(JsonSerializer.Serialize(settings))!.CleanMemoryBeforeGame,
            "Disabled survives a settings round trip");

        const ulong GiB = 1UL << 30;
        var ample = new SystemMemoryHeadroom(16 * GiB, 8 * GiB, 24 * GiB, 10 * GiB);
        SystemMemoryHeadroom? LowRam() => ample with { AvailablePhysicalBytes = LauncherMemoryCleanup.LowPhysicalBytes - 1 };
        int requests = 0, stages = 0;
        Task<int> Start(CancellationToken _) => Task.FromResult(++requests - 1);
        check(await LauncherMemoryCleanup.BeforeGameAsync(false, default, Start, () => throw new InvalidOperationException())
            == MemoryCleanupResult.Disabled && requests == 0, "Disabled never samples or elevates");
        foreach (var sample in new SystemMemoryHeadroom?[]
        {
            null, default(SystemMemoryHeadroom), ample,
            ample with { AvailablePhysicalBytes = LauncherMemoryCleanup.LowPhysicalBytes },
            ample with { AvailablePageFileBytes = 0 },
            ample with { TotalPhysicalBytes = GiB, AvailablePhysicalBytes = 2 * GiB },
        })
        {
            check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, Start, () => sample, () => stages++)
                == MemoryCleanupResult.Skipped && requests == 0 && stages == 0,
                "Healthy, commit-only or unknown physical pressure never shows cleanup or elevates");
        }
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, Start, LowRam, () => stages++)
            == MemoryCleanupResult.Completed && requests == 1 && stages == 1, "One request under physical pressure");
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, Start, LowRam) == MemoryCleanupResult.Unavailable
            && requests == 2, "An unsupported OS operation is never retried");
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, _ => throw new Win32Exception(1223), LowRam)
            == MemoryCleanupResult.Declined, "Declining UAC is nonfatal");
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, _ => throw new TimeoutException(), LowRam)
            == MemoryCleanupResult.TimedOut, "Timeout is nonfatal");
        using var atStage = new CancellationTokenSource();
        bool requested = false;
        try
        {
            await LauncherMemoryCleanup.BeforeGameAsync(true, atStage.Token, _ =>
            {
                requested = true;
                return Task.FromResult(0);
            }, LowRam, atStage.Cancel);
            check(false, "Stop on entering cleanup cancels launch");
        }
        catch (OperationCanceledException) { check(!requested, "Stop on entering cleanup prevents elevation"); }
        using var cancel = new CancellationTokenSource();
        try
        {
            await LauncherMemoryCleanup.BeforeGameAsync(true, cancel.Token, _ =>
            {
                cancel.Cancel();
                return Task.FromResult(0);
            }, LowRam);
            check(false, "Stop while prompting must cancel game startup");
        }
        catch (OperationCanceledException) { check(true, "Stop respected"); }
        try
        {
            await LauncherMemoryCleanup.BeforeGameAsync(true, cancel.Token, Start);
            check(false, "Pre-cancelled launch must stop");
        }
        catch (OperationCanceledException) { check(requests == 2, "Cancelled launch never elevates"); }
        if (!OperatingSystem.IsWindows()) return;
        string ticket = Guid.NewGuid().ToString("N");
        string[] args = [LauncherMemoryCleanup.Switch, ticket];
        int purges = 0;
        bool Purge() { purges++; return true; }
        check(LauncherMemoryCleanup.RunHelper(args, Purge, LowRam) != 0 && purges == 0, "No orphan requests");
        using var gate = new EventWaitHandle(true, EventResetMode.AutoReset, @"Local\LauncherVI.Memory." + ticket);
        check(LauncherMemoryCleanup.RunHelper([.. args, "extra"], Purge, LowRam) != 0 && purges == 0, "No other arguments");
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default,
            _ => Task.FromResult(LauncherMemoryCleanup.RunHelper(args, Purge, () => ample)), LowRam)
            == MemoryCleanupResult.Skipped && purges == 0, "Recovered RAM during consent prevents cleanup");
        check(LauncherMemoryCleanup.RunHelper(args, Purge, LowRam) != 0 && purges == 0, "Skipped ticket cannot replay");
        gate.Set();
        check(LauncherMemoryCleanup.RunHelper(args, Purge, LowRam) == 0 && purges == 1, "Only the requested operation");
        check(LauncherMemoryCleanup.RunHelper(args, Purge, LowRam) != 0 && purges == 1, "No replay");

        var commands = new List<int>();
        check(LauncherMemoryCleanup.RunMemoryListCommands(cmd => { commands.Add(cmd); return 0; })
            && commands.SequenceEqual([LauncherMemoryCleanup.CommandTrimWorkingSets, LauncherMemoryCleanup.CommandPurgeStandbyList]),
            "Trims working sets (2) then purges full standby list (4)");
        commands.Clear();
        check(!LauncherMemoryCleanup.RunMemoryListCommands(cmd => { commands.Add(cmd); return cmd == LauncherMemoryCleanup.CommandTrimWorkingSets ? unchecked((int)0xC0000022) : 0; })
            && commands.Count == 2,
            "Still attempts standby purge if trim fails, and reports failure");

        // Memory headroom precheck (Issue #182: VODKA/larp throttle workers below 2 GiB free/commit)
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
