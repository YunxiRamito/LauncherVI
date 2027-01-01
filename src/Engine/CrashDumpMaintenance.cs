namespace LauncherVI.Engine;

internal sealed record DumpPolicy(bool Enabled, int RetentionDays, int MaxTotalMb, IEnumerable<string> Executables);

internal sealed class CrashDumpMaintenance(Func<IEnumerable<string>> installedExecutables)
{
    private int _active;

    internal async Task<bool> RunAsync(string trigger, DumpPolicy settings, Func<bool> inUse, CancellationToken stop)
    {
        if (stop.IsCancellationRequested || !settings.Enabled ||
            Interlocked.Exchange(ref _active, 1) != 0) return false;
        try
        {
            int retentionDays = settings.RetentionDays;
            int maxTotalMb = settings.MaxTotalMb;
            var configured = settings.Executables.ToArray();
            var names = await Task.Run(() => installedExecutables().Concat(configured)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), stop);
            stop.ThrowIfCancellationRequested();
            bool skipTemp = inUse();
            var result = await Task.Run(() => LauncherCrashDumpCleanup.PruneAuto(
                LauncherPaths.DataDir, LauncherPaths.LogDir, LauncherCrashDumpCleanup.ResolveSystemCrashDumpsDir(),
                names, retentionDays, maxTotalMb, skipTemp, shouldStop: () => stop.IsCancellationRequested,
                token: stop), stop);
            if (result.Deleted == 0 && result.Failed == 0) return false;
            LauncherLog.Write("cleanup",
                $"自动清理旧崩溃转储（{trigger}，{retentionDays} 天 / {maxTotalMb} MB）：清理 {result.Deleted} 份，释放 {LauncherPaths.FormatBytes(result.FreedBytes)}，剩余 {result.RemainingCount} 份（{LauncherPaths.FormatBytes(result.RemainingBytes)}），失败 {result.Failed} 份");
            return !stop.IsCancellationRequested;
        }
        finally { Volatile.Write(ref _active, 0); }
    }
}
