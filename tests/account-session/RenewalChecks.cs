using LauncherVI;
using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

internal static class RenewalChecks
{
    internal static async Task RunAsync()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Console.WriteLine("PASS renewal " + name);
        }

        using var stop = new CancellationTokenSource();
        var profile = new LauncherAccount("user", "test", "", []) { Uid = 10 };
        var session = new Snapshot(10, "local-placeholder", null);
        var delayed = new TaskCompletionSource<LauncherRenewalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0, updates = 0;
        var coordinator = new AccountRenewal(() => profile, () => session, () => false,
            (_, _, _) => ++requests == 1 ? delayed.Task : Task.FromResult(LauncherRenewalOutcome.TransientFailure),
            (_, _, _) => updates++, stop.Token, TimeProvider.System);
        var previous = coordinator.ForPluginAsync(session.Token!, default);
        var queued = coordinator.ForRequestAsync(session, default);
        await coordinator.TickAsync().WaitAsync(TimeSpan.FromSeconds(1));
        Check(requests == 1 && !queued.IsCompleted, "timer skips overlapping work");
        session = new Snapshot(10, "local-placeholder", null);
        await coordinator.ForPluginAsync(session.Token!, default).WaitAsync(TimeSpan.FromSeconds(1));
        Check(requests == 2, "fresh login does not inherit wait or cooldown");
        await coordinator.ForPluginAsync(session.Token!, default);
        Check(requests == 2, "duplicate rejection rate limited");
        delayed.SetResult(LauncherRenewalOutcome.Rejected);
        Check(!await previous && !await queued && updates == 0, "late response and queued work discarded");

        var busy = new TaskCompletionSource<LauncherRenewalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator = new AccountRenewal(() => profile, () => session, () => false, (_, _, _) => busy.Task,
            (_, _, _) => updates++, stop.Token, TimeProvider.System);
        var active = coordinator.ForRequestAsync(session, default);
        queued = coordinator.ForPluginAsync(session.Token!, default);
        stop.Cancel();
        Check(!await queued.WaitAsync(TimeSpan.FromSeconds(1)), "shutdown releases queued work");
        busy.SetResult(LauncherRenewalOutcome.Renewed);
        Check(!await active && updates == 0, "no publication after shutdown");
    }
}
