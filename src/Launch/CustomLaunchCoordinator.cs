using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class CustomLaunchCoordinator(LaunchPreparation preparation, ModuleLifetime lifetime,
    GamePreflight preflight, Func<LauncherSettings> read, Func<string> gameExe, Func<bool> current)
{
    internal async Task RunAsync(Func<Task> configure, bool expand, Action expandButton, Func<Task> showLoading,
        Action started, Func<Task> paint, Func<Task> dismiss,
        LarpSafeMode.Prompt chooseMode,
        Func<LaunchPlan, GpuAdapter?, CancellationToken, Task> prepareHeap, Func<CancellationToken, Task> clean,
        Func<LaunchPlan, CancellationToken, Task<LaunchSessions.Attempt>> begin, Func<Action<string>> progress,
        Action<GameSettingsSession.Run> safeMode, Action updateStop, Action<LaunchSessions.Attempt, int?> release,
        Action<string> hint, Func<string, string, Task> error, Func<string, string> text,
        Action<CustomLaunchFailure> report,
        Func<LaunchSessions.Attempt, LaunchPlan, LauncherLarpLaunch.Output?, GpuAdapter?, CloudBackupSession?, Task> watch,
        Action<LaunchSessions.Attempt?> ensureWatcher, Func<Task> restore, string repo, IDisposable operation, PrepareCloudSave prepareCloud)
    {
        var custom = await CustomLaunch.CaptureAsync(read,
            () => current() && !preparation.Active && !preparation.ForceStopped, lifetime.Token);
        if (custom is null) return;
        if (!custom.Exists)
        {
            await configure();
            return;
        }
        var flow = new CustomLaunchFlow(preparation, lifetime, report);
        if (LauncherExe.IsXboxTitle(custom.Executable))
        {
            flow.Fail("launch-executable");
            await error("launchFailedTitle", text("launchXboxTitleAsPort"));
            return;
        }

        LaunchSessions.Attempt? attempt = null;
        await flow.RunAsync(StartAsync, () => !current() || attempt is { IsVisible: false },
            () => ensureWatcher(attempt), async detail =>
            {
                attempt?.AbortPreparation();
                await dismiss();
                if (current()) await error("launchFailedTitle", detail);
            }, restore);

        async Task StartAsync(CancellationToken token)
        {
            string? resolved = null;
            bool Current() => current() && !preparation.ForceStopped && custom.Matches(read(), resolved);
            var stages = new LaunchStages(false, false, false, "", Current);
            try
            {
                await stages.PresentAsync(lifetime, expand, () => { }, expandButton, updateStop,
                    showLoading, paint, token, started);
            }
            catch (LaunchSupersededException) { return; }
            token.ThrowIfCancellationRequested();
            if (!Current()) return;
            if (custom.IsLarp || custom.AutoLmb || custom.AutoWingVIn)
                resolved = await preflight.ResolveNestedGameDirectoryAsync(token, current: Current);
            if (!Current()) return;
            token.ThrowIfCancellationRequested();
            string gameDir = read().GameDir;
            var (localPlan, gpu, menuSettings, missingGame) = custom.Prepare(gameDir, gameExe());
            if (missingGame)
            {
                flow.Fail("launch-game-dir");
                await dismiss();
                if (Current()) await error("launchFailedTitle", text("launchGameDirInvalidHint"));
                return;
            }
            var mode = custom.IsLarp ? await LarpSafeMode.ChooseAsync(localPlan, Current, chooseMode, token) : LarpSafeMode.Choice.Automatic;
            if (mode == LarpSafeMode.Choice.Cancel)
            {
                if (Current()) hint("launchCancelled");
                return;
            }
            if (token.IsCancellationRequested || !Current()) return;
            var cloud = await prepareCloud(repo, localPlan, operation, Current, token);
            token.ThrowIfCancellationRequested();
            if (cloud.Stop)
            {
                await dismiss();
                if (Current()) await error("launchFailedTitle", text("savesCloudReplaceFailed"));
                return;
            }
            token.ThrowIfCancellationRequested();
            if (!Current()) return;
            if (menuSettings is not null)
                LauncherLaunch.SyncRuntimeMenuSettings(localPlan, menuSettings, LauncherPaths.DataDir);
            var output = custom.IsLarp ? new LauncherLarpLaunch.Output() : null;
            flow.Stage = "launch-process";
            if (!await CustomLaunch.HandoffAsync(custom.IsLarp, Current,
                () => CustomLaunch.EnsureScriptPackageGameDir(localPlan, gameDir),
                () => prepareHeap(localPlan, gpu, token),
                () => clean(token), async () =>
                {
                    attempt = await begin(localPlan, token);
                    return attempt.IsVisible;
                }, token) || attempt is null) return;

            await flow.TrackAsync(async () =>
            {
                var settingsRun = attempt.Settings;
                var run = await CustomGameRun.StartAsync(lifetime, localPlan, attempt, mode, output, custom.AutoLmb,
                    custom.ConsoleEnabled, progress(), () => safeMode(settingsRun), updateStop, token);
                var process = run.Game;
                if (run.Error is { } detail)
                {
                    if (run.Exit != unchecked((int)0xC000013A))
                        flow.Fail("launch-early-exit", code: run.Exit);
                    release(attempt, run.Exit);
                    await lifetime.RunAsync("custom.dismiss", dismiss);
                    if (Current()) await error("launchExitTitle", detail);
                    return;
                }
                lifetime.TryRun("launch.stop-button", updateStop);
                if (custom.AutoLmb || custom.IsLarp)
                    await GameWindowObserver.ObserveStartupWindowAsync(process, token);
                await lifetime.RunAsync("custom.dismiss", dismiss);
                token.ThrowIfCancellationRequested();
                if (current() && attempt.IsVisible && !attempt.CloseRequested)
                {
                    lifetime.TryRun("custom.running", () => hint("customRepositoryRunning"));
                }
            }, () => attempt.NeedsWatcher,
                () => watch(attempt, localPlan, output, gpu, cloud.Backup));
        }
    }
}
