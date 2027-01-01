using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Task<bool> RestartGameAsync(GameExitRetry retry, string repo, GpuAdapter? gpu, string? runPortDir,
        string? runVersion, RepositoryVersion? runContract, CloudBackupSession? cloud)
    {
        int generation = _preparation.Generation;
        var lifetime = _modules.GameLaunch;
        var plan = retry.Plan;
        var restart = retry.Prepare(gpu, cloud, () =>
        {
            if (!_launchWrites.TryRecordLaunch())
                LauncherLog.Write("launch", "游戏已启动，本次启动统计未保存。");
        }, error =>
        {
            _operationReports.ReportLaunchFailure("launch-process", error: error, repo: repo, operation: "SeriesS",
                elapsedSeconds: (DateTime.UtcNow - _preparation.StartedAt)?.TotalSeconds);
            ShowLauncherNotice("game.retry", _text.Get("launchFailedTitle"), error.Message);
            SetLaunchHint(null);
        });
        var dispatcher = DispatcherQueue;
        return GameExitRetry.RunAsync(lifetime,
            () => BeginPluginLaunchAsync(plan, repo, string.Empty, note => LauncherLog.Write("plugins", note),
                recovery: restart.Output != null, recoveryGpu: restart.Gpu, token: lifetime.Token),
            () => CanContinueGameExit(generation) && !_preparation.ForceStopped,
            attempt => retry.Start(lifetime, _settingsSession.Current.Ui.LogMode, restart.Output,
                () => dispatcher.TryEnqueue(() => ConfirmGameSafeMode(attempt.Settings))),
            () =>
            {
                lifetime.TryRun("game.retry-stop", UpdateForceStopButton);
                SetLaunchHint(_text.Get(restart.Hint));
            },
            attempt => WatchGameExitAsync(attempt, plan, repo, restart.Output, restart.Gpu,
                retried: true, runVersion: runVersion, runContract: runContract, runPortDir: runPortDir, cloud: restart.Cloud),
            restart.Record, restart.Failure, attempt => EnsureStartupWatcher(attempt));
    }
}
