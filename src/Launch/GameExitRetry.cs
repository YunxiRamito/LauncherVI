using System.Diagnostics;
using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum GameRetryKind { Larp, SeriesS }

internal sealed record GameExitRetry(GameRetryKind Kind, LaunchPlan Plan)
{
    internal sealed record Restart(LauncherLarpLaunch.Output? Output, GpuAdapter? Gpu, CloudBackupSession? Cloud,
        string Hint, Action? Record, Action<Exception> Failure);

    internal Restart Prepare(GpuAdapter? gpu, CloudBackupSession? cloud, Action record, Action<Exception> report) =>
        Kind == GameRetryKind.Larp
            ? new(new LauncherLarpLaunch.Output(), gpu, cloud, "launchLarpRecovery", null,
                error => LauncherLog.Write("launch", $"larp: recovery launch failed: {error.Message}"))
            : new(null, null, cloud, "launchSeriesSRetry", record, report);

    internal static GameExitRetry? Select(GameExitResult exit, LaunchPlan plan, LauncherLarpLaunch.Output? output,
        GpuAdapter? gpu, bool seriesEnabled, LauncherAdapter? adapter)
    {
        if (!exit.CanRetry) return null;
        int code = exit.Evidence.Code;
        if (output is not null || LauncherLarpLaunch.IsPackage(plan.Exe))
        {
            // A Larp failure that cannot be recovered must not fall through to another strategy.
            if (output is null) return null;
            var recovery = LauncherLarpLaunch.RecoveryPlan(plan, gpu, code, output.Failures, exit.Retried);
            return recovery is null ? null : new(GameRetryKind.Larp, Copy(recovery, recovery.Args));
        }

        if (!seriesEnabled || adapter is null || !LauncherLaunch.SupportsSeriesS(adapter)
            || LauncherLaunch.HasSeriesS(plan.Args, adapter)) return null;
        if (code is not (1 or -1) && !LauncherLaunch.DescribeExitCode(code).IsCrash) return null;
        if (LauncherLaunch.ScanVictoryLog(exit.Evidence.StartedUtc.ToLocalTime(), plan.Workdir) is { Error.Length: > 0 })
            return null;
        return new(GameRetryKind.SeriesS, Copy(plan, LauncherLaunch.WithSeriesS(plan.Args, adapter)));
    }

    internal static async Task<bool> RunAsync(ModuleLifetime lifetime, Func<Task<LaunchSessions.Attempt>> begin,
        Func<bool> current, Func<LaunchSessions.Attempt, Process> start, Action started,
        Func<LaunchSessions.Attempt, Task> observe, Action? record, Action<Exception> failure,
        Action<LaunchSessions.Attempt?> ensureWatcher)
    {
        LaunchSessions.Attempt? attempt = null;
        try
        {
            if (lifetime.Token.IsCancellationRequested || !current()) return false;
            attempt = await begin();
            if (!attempt.IsVisible || lifetime.Token.IsCancellationRequested || !current()) return false;
            var process = start(attempt);
            attempt.AttachGame(process, process.Id);
            lifetime.TryRun("game.retry-display", started);
            _ = lifetime.ObserveAsync("game.exit", observe(attempt));
            if (record != null) lifetime.TryRun("game.series-s-record", record);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or System.ComponentModel.Win32Exception)
        {
            if (current() && attempt is not { IsVisible: false })
                lifetime.TryRun("game.retry-failure", () => failure(error));
            return attempt?.HasStartedGame == true;
        }
        finally { lifetime.Cleanup("game.retry-watcher", () => ensureWatcher(attempt)); }
    }

    // A retry receives fresh plugin contributions. They must not rewrite evidence from the failed run.
    private static LaunchPlan Copy(LaunchPlan plan, List<string> args) => new()
    {
        Exe = plan.Exe,
        Workdir = plan.Workdir,
        Args = args,
        Env = new(plan.Env, plan.Env.Comparer),
        Context = new(plan.Context, plan.Context.Comparer),
        Notes = [.. plan.Notes]
    };
}
