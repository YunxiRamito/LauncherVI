using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private int _autoCleaningCrashDumps;

    /// <summary>
    /// 后台按保守策略清理旧崩溃转储（始终保留最近 24 小时与各来源最新份数，仅清理白名单目录）。
    /// </summary>
    private void ScheduleAutoCleanCrashDumps(string trigger)
    {
        if (_closed)
            return;
        var settings = LauncherRuntime.Settings;
        if (!settings.CrashDumps.AutoClean)
            return;
        if (Interlocked.Exchange(ref _autoCleaningCrashDumps, 1) != 0)
            return;

        int retentionDays = settings.CrashDumps.RetentionDays;
        int maxTotalMb = settings.CrashDumps.MaxTotalMb;
        string[] portExes = LauncherInstalledBuilds.Load().Select(b => b.FileName)
            .Concat(settings.Installed.Values.Select(port => port.Exe))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? systemDir = LauncherCrashDumpCleanup.ResolveSystemCrashDumpsDir();

        _ = Task.Run(() =>
        {
            try
            {
                if (_closed)
                    return;
                bool skipTemp = ShaderCacheInUse();
                var result = LauncherCrashDumpCleanup.PruneAuto(
                    LauncherPaths.DataDir, LauncherPaths.LogDir, systemDir, portExes,
                    retentionDays: retentionDays, maxTotalMb: maxTotalMb,
                    skipTitleTemp: skipTemp, shouldStop: () => _closed);
                if (result.Deleted > 0 || result.Failed > 0)
                {
                    LauncherLog.Write("cleanup",
                        $"自动清理旧崩溃转储（{trigger}，{retentionDays} 天 / {maxTotalMb} MB）：清理 {result.Deleted} 份，释放 {LauncherPaths.FormatBytes(result.FreedBytes)}，剩余 {result.RemainingCount} 份（{LauncherPaths.FormatBytes(result.RemainingBytes)}），失败 {result.Failed} 份");
                    if (!_closed)
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!_closed)
                                PreferencesPane.RefreshCrashDumps();
                        });
                }
            }
            catch (Exception error)
            {
                LauncherLog.Write("cleanup", $"自动清理旧崩溃转储（{trigger}）跳过：{error.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _autoCleaningCrashDumps, 0);
            }
        });
    }
}
