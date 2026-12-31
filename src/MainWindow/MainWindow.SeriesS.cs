using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Series S retry. Some ports crash on startup when they cannot find the Series S
/// profile the console expects. The source launcher watches for that crash and
/// relaunches once with the Series S flags; this mirrors it.
/// </summary>
public sealed partial class MainWindow
{
    private async Task<bool> RetryWithSeriesSAsync(LaunchPlan retry, string repo, string? runPortDir,
        string? runVersion, RepositoryVersion? runContract, CloudBackupSession? cloud)
    {
        int generation = _launchFlowGeneration;
        LauncherLog.Write("launch", $"Series S 重试：{repo} {LauncherLaunch.DescribeArgv(retry.Args)}");
        LaunchSessions.Attempt? attempt = null;
        try
        {
            // 重试同样是"一次启动"：插件要重新拿到 Contribute / Launching / Started，
            // 否则一个启动周期里会出现两次 Exited、零次 Started。
            attempt = await BeginPluginLaunchAsync(retry, repo, string.Empty,
                note => LauncherLog.Write("plugins", note));
            if (!attempt.IsVisible || !CanContinueGameExit(generation) || _forceStoppedByUser)
                return false;
            var process = LauncherExe.StartDetached(retry.Exe, retry.Args, retry.Workdir, retry.Env,
                _settingsSession.Current.Ui.LogMode);
            attempt.AttachGame(process, process.Id);
            _modules.GameLaunch.TryRun("game.series-s-stop", UpdateForceStopButton);
            _modules.GameLaunch.TryRun("game.series-s-hint", () => SetLaunchHint(_text.Get("launchSeriesSRetry")));
            _ = _modules.GameLaunch.ObserveAsync("game.exit", WatchGameExitAsync(attempt, retry, repo, retried: true,
                runVersion: runVersion, runContract: runContract, runPortDir: runPortDir, cloud: cloud));
            _modules.GameLaunch.TryRun("game.series-s-record", () =>
            {
                if (!_launchWrites.TryRecordLaunch())
                    LauncherLog.Write("launch", "游戏已启动，本次启动统计未保存。");
            });
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or System.ComponentModel.Win32Exception)
        {
            if (CanContinueGameExit(generation) && !_forceStoppedByUser && attempt is not { IsVisible: false })
            {
                OperationReports.ReportLaunchFailure("launch-process", error: error, repo: repo, operation: "SeriesS",
                    elapsedSeconds: (DateTime.UtcNow - _preparation.StartedAt)?.TotalSeconds);
                ShowLauncherNotice("game.retry", _text.Get("launchFailedTitle"), error.Message);
                SetLaunchHint(null);
            }
            return attempt?.HasStartedGame == true;
        }
        finally
        {
            EnsureStartupWatcher(attempt);
        }
    }
}
