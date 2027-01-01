using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void ScheduleAutoCleanCrashDumps(string trigger)
    {
        if (_closed) return;
        var module = _modules.GameLaunch;
        _ = module.RunAsync("game.dump-cleanup", async () =>
        {
            var settings = _settingsSession.Current;
            var dumps = settings.CrashDumps;
            var policy = new DumpPolicy(dumps.AutoClean, dumps.RetentionDays, dumps.MaxTotalMb,
                settings.Installed.Values.Select(port => port.Exe));
            if (await _dumpMaintenance.RunAsync(trigger, policy, ShaderCacheInUse, module.Token)
                && !_closed && !module.Token.IsCancellationRequested)
                PreferencesPane.RefreshCrashDumps();
        });
    }
}
