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

        int requests = 0;
        Task<int> Start(CancellationToken _) => Task.FromResult(++requests - 1);
        check(await LauncherMemoryCleanup.BeforeGameAsync(false, default, Start) == MemoryCleanupResult.Disabled
            && requests == 0, "Disabled never elevates");
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, Start) == MemoryCleanupResult.Completed
            && requests == 1, "One request per launch");
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, Start) == MemoryCleanupResult.Unavailable
            && requests == 2, "An unsupported OS operation is never retried");
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, _ => throw new Win32Exception(1223))
            == MemoryCleanupResult.Declined, "Declining UAC is nonfatal");
        check(await LauncherMemoryCleanup.BeforeGameAsync(true, default, _ => throw new TimeoutException())
            == MemoryCleanupResult.TimedOut, "Timeout is nonfatal");
        using var cancel = new CancellationTokenSource();
        try
        {
            await LauncherMemoryCleanup.BeforeGameAsync(true, cancel.Token, _ =>
            {
                cancel.Cancel();
                return Task.FromResult(0);
            });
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
        check(LauncherMemoryCleanup.RunHelper(args, Purge) != 0 && purges == 0, "No orphan requests");
        using var gate = new EventWaitHandle(true, EventResetMode.AutoReset, @"Local\LauncherVI.Memory." + ticket);
        check(LauncherMemoryCleanup.RunHelper([.. args, "extra"], Purge) != 0 && purges == 0, "No other arguments");
        check(LauncherMemoryCleanup.RunHelper(args, Purge) == 0 && purges == 1, "Only the requested operation");
        check(LauncherMemoryCleanup.RunHelper(args, Purge) != 0 && purges == 1, "No replay");
    }
}
