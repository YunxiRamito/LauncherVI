using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;

namespace LauncherVI;

/// <summary>
/// Series S retry. Some ports crash on startup when they cannot find the Series S
/// profile the console expects. The source launcher watches for that crash and
/// relaunches once with the Series S flags; this mirrors it.
/// </summary>
public sealed partial class MainWindow
{
    private bool _seriesSRetryAttempted;

    /// <summary>Should this crash trigger a Series S relaunch?</summary>
    private bool ShouldRetryWithSeriesS(int exitCode, LaunchPlan plan, LauncherAdapter adapter, string repo)
    {
        if (_seriesSRetryAttempted || _closed || _gameProcess is not null)
            return false;
        if (!LauncherLaunch.SupportsSeriesS(adapter))
            return false;
        if (LauncherLaunch.HasSeriesS(plan.Args, adapter))
            return false;

        // Only the classic startup-crash codes are worth a retry; a clean exit or a
        // user cancellation must never relaunch the game behind their back.
        var diagnosis = LauncherLaunch.DescribeExitCode(exitCode);
        if (!diagnosis.IsCrash && exitCode != 1 && exitCode != -1)
            return false;

        // A fatal engine error in the log means the port is broken, not misconfigured.
        var evidence = LauncherLaunch.ScanVictoryLog(DateTime.Now.AddMinutes(-30), plan.Workdir);
        if (evidence is { Error.Length: > 0 })
            return false;

        var settings = LauncherRuntime.Settings;
        return settings.Launch.AutoRetrySeriesS && repo.Length > 0;
    }

    private async Task RetryWithSeriesSAsync(LaunchPlan plan, LauncherAdapter adapter, string repo, string? runPortDir)
    {
        _seriesSRetryAttempted = true;
        var args = LauncherLaunch.WithSeriesS(plan.Args, adapter);
        var retry = new LaunchPlan
        {
            Exe = plan.Exe,
            Args = args,
            Env = plan.Env,
            Context = plan.Context,
            Notes = plan.Notes,
            Workdir = plan.Workdir,
        };

        LauncherLog.Write("launch", $"Series S 重试：{repo} {LauncherLaunch.DescribeArgv(args)}");
        LaunchSessionInfo? pluginSession = null;
        Process? process = null;
        try
        {
            // 重试同样是"一次启动"：插件要重新拿到 Contribute / Launching / Started，
            // 否则一个启动周期里会出现两次 Exited、零次 Started。
            pluginSession = await BeginPluginLaunchAsync(retry, repo, string.Empty, note => LauncherLog.Write("plugins", note));
            if (_closed || _exitRequested || _lifetime.IsCancellationRequested || _forceStoppedByUser ||
                !ReferenceEquals(pluginSession, _pluginSession))
                return;
            process = LauncherExe.StartDetached(retry.Exe, retry.Args, retry.Workdir, retry.Env,
                LauncherRuntime.Settings.Ui.LogMode);
            _gameProcess = process;
            MarkPluginSessionStarted(pluginSession, process);
            new GameSettingsSession.Run(repo).Started(process);
            UpdateForceStopButton();
            _watchedGameProcess = process;
            _ = WatchGameExitAsync(process, pluginSession, retry, repo, runPortDir: runPortDir);
            var settings = LauncherRuntime.Settings;
            settings.Stats.Launches++;
            settings.Stats.LastLaunchAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
            LauncherRuntime.Save();
            SetLaunchHint(_text.Get("launchSeriesSRetry"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or System.ComponentModel.Win32Exception)
        {
            if (!_closed && !_lifetime.IsCancellationRequested && !_forceStoppedByUser)
                ReportLaunchFailure("launch-process", error: error, repo: repo, operation: "SeriesS",
                    elapsedSeconds: (DateTime.UtcNow - _launchFlowStartedAt)?.TotalSeconds);
            ShowLauncherNotice("game.retry", _text.Get("launchFailedTitle"), error.Message);
            SetLaunchHint(null);
        }
        finally
        {
            EnsureStartupWatcher(process, repo, pluginSession);
        }
    }
}
