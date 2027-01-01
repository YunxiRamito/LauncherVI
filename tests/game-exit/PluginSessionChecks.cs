using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

// Control only the host boundary. Session ownership, handoff and notifications are production code.
internal sealed class LauncherPluginHost
{
    internal record Entry(bool Enabled, PluginLaunchNotifications LaunchNotifications);
    internal List<Entry> Plugins { get; } = [];
    internal List<string> Events { get; } = [];
    internal TaskCompletionSource<List<string>> Delayed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<List<string>> ApplyModsAsync(LaunchPlan plan, string repo, string id, string version, CancellationToken token)
        => repo == "slow" ? Delayed.Task : Task.FromResult(new List<string>());
    internal void NotifyLaunching(LaunchSessionInfo info) => Events.Add("begin " + info.RepositoryId);
    internal void NotifyStarted(LaunchSessionInfo info) => Events.Add("start " + info.RepositoryId);
    internal void NotifyExited(GameExitInfo info) => Events.Add("exit " + info.RepositoryId);
    internal void NotifyProcess(GameProcessEvent change) { }
}

internal static class PluginSessionChecks
{
    private sealed class Observer(Func<Task<bool>> release) : ILaunchHandoffObserver
    {
        public Task<bool> PrepareForGameLaunchAsync(CancellationToken token) => release();
        public void OnGameLaunching(LaunchSessionInfo info) { }
        public void OnGameStarted(LaunchSessionInfo info) { }
        public void OnGameExited(GameExitInfo info) { }
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var host = new LauncherPluginHost();
        var coordinator = new PluginLaunchCoordinator(() => host, new());
        int pending = 0;
        Task<LaunchSessions.Attempt> Begin(string repo, CancellationToken token = default) =>
            coordinator.BeginAsync(new(), repo, "", _ => throw new IOException(), false, null, () => pending++, token);
        async Task ExpectCancelled(Task<LaunchSessions.Attempt> work)
        {
            try { await work.WaitAsync(TimeSpan.FromSeconds(5)); check(false, "obsolete handoff accepted"); }
            catch (OperationCanceledException) { check(true, "obsolete handoff cancelled"); }
        }

        var slow = Begin("slow");
        var current = await Begin("new");
        host.Delayed.SetResult([]);
        await ExpectCancelled(slow);
        check(current.IsVisible && host.Events.SequenceEqual(["begin new"]), "late mod result cannot replace new session");
        await ExpectCancelled(Begin("cancelled", new CancellationToken(true)));
        check(current.IsVisible, "pre-cancelled handoff retains the visible session");
        current.AbortPreparation();

        foreach (string scenario in new[] { "cancel", "replace-cancel", "replace-late" })
        {
            host.Events.Clear();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observer = new Observer(() => { entered.TrySetResult(); return gate.Task; });
            host.Plugins.Add(new(true, new(observer, (_, _) => { })));
            using var stop = new CancellationTokenSource();
            try
            {
                var old = Begin("old", stop.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                host.Plugins.Clear();
                bool replace = scenario != "cancel";
                var next = replace ? await Begin("retry") : null;
                if (scenario == "replace-late") gate.SetResult(false);
                else stop.Cancel();
                await ExpectCancelled(old);
                check(coordinator.Sessions.Plugin == next?.Info && pending == 0, "cancel releases original handoff only");
                next?.AbortPreparation();
                check(host.Events.SequenceEqual(replace ? ["begin old", "exit old", "begin retry", "exit retry"]
                    : new[] { "begin old", "exit old" }), "balanced notifications despite cancellation");
            }
            finally { gate.TrySetResult(true); }
        }
        host.Plugins.Add(new(true, new(new Observer(() => Task.FromResult(false)), (_, _) => { })));
        var failed = await Begin("unconfirmed");
        check(failed.IsVisible && pending == 1, "failed logger cannot suppress pending handoff notice");
        failed.AbortPreparation();
    }
}
