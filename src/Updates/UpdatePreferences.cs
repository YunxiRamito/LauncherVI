using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

internal sealed class UpdatePreferences(ModuleLifetime lifetime, UpdateSettingsWrites writes,
    StartupUpdateCheck startup, UpdateOperation check, UpdateOperation download, Func<bool> playing,
    Action stopNotes, Action invalidate, Action resume, Func<UpdateUiSnapshot> current,
    Func<string?> availableVersion, Action<UpdateUiSnapshot> publish, Action rejected)
{
    internal void ModeChanged(object? sender, string mode) =>
        lifetime.TryRun("update.mode", () =>
        {
            string normalized = UpdateSettings.NormalizeMode(mode);
            var result = startup.ChangeMode(normalized == UpdateSettings.ModeManual, normalized == UpdateSettings.ModeSilent,
                () => writes.SetMode(normalized), playing, check, download, stopNotes,
                () => lifetime.TryRun("update.invalidate", invalidate), resume);
            if (result == StartupUpdateCheck.ModeChange.Rejected)
            {
                rejected();
                return;
            }

            var snapshot = current();
            if (result == StartupUpdateCheck.ModeChange.Stopped &&
                snapshot is { Activity: UpdateUiActivity.Downloading, BackgroundDownload: true } &&
                availableVersion() is { } version)
                snapshot = new(UpdateUiActivity.Available, version, CanInstall: true,
                    SourceConfigured: UpdateTrustConfiguration.Compiled.IsConfigured);
            publish(snapshot);
            LauncherLog.Write("update", $"更新方式已切换为：{normalized}");
        });

    internal void SourceChanged(object? sender, (bool AutoProbe, string PreferredSource) pref) =>
        lifetime.TryRun("update.source", () =>
        {
            if (!writes.SetSource(pref.AutoProbe, pref.PreferredSource ?? string.Empty))
            {
                rejected();
                return;
            }
            publish(current());
            LauncherLog.Write("update", pref.AutoProbe ? "更新源设置：已开启自动测速选源" : "更新源设置：已关闭自动测速");
        });
}
