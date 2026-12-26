using LauncherVI.Engine;

internal static class ScoutPersistenceChecks
{
    internal static void Run(Action<bool, string> check)
    {
        string path = LauncherPaths.SettingsFile;
        string marker = path + ".scout-off";
        check(!File.Exists(path) && !File.Exists(marker), "Scout test requires fresh isolated settings");
        try
        {
            check(LauncherSettingsStore.CommitScoutChoice(false, true, 21) == ScoutChoiceSave.Saved &&
                !LauncherSettingsStore.Current.Telemetry.StarScoutChoicePending, "Initial refusal stays local");
            check(LauncherSettingsStore.CommitScoutChoice(true, false, 0) == ScoutChoiceSave.Saved &&
                LauncherSettingsStore.Reload().Telemetry is { ConsentState: "accepted", StarScoutSyncUid: 0,
                    StarScoutChoicePending: true }, "Guest grant remains pending until sign-in");
            if (!OperatingSystem.IsWindows()) return;

            // Withhold FileShare.Delete to deny atomic rename, but allow disk snapshots.
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                check(LauncherSettingsStore.CommitScoutChoice(false, false, 21) == ScoutChoiceSave.WithdrawalMarkerOnly
                    && File.Exists(marker), "Locked settings save withdrawal separately");
                check(LauncherSettingsStore.Reload().Telemetry is { ConsentState: "declined", StarScoutSyncUid: 21,
                    StarScoutChoicePending: true }, "Withdrawal overrides stale grant on disk and keeps original account");
                check(LauncherSettingsStore.CommitScoutChoice(true, false, 21) == ScoutChoiceSave.Failed &&
                    LauncherSettingsStore.Current.Telemetry.ConsentState == "declined" && File.Exists(marker),
                    "Failed grant never removes the last durable refusal");
            }
            check(LauncherSettingsStore.CommitScoutChoice(false, false, 21) == ScoutChoiceSave.Saved &&
                !File.Exists(marker), "Withdrawal retry persists and clears marker");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                check(LauncherSettingsStore.CommitScoutChoice(true, false, 99) == ScoutChoiceSave.Failed &&
                    LauncherSettingsStore.Current.Telemetry is { ConsentState: "declined", StarScoutSyncUid: 21 },
                    "Failed opt-in cannot enable collection or change account");
            }
            check(LauncherSettingsStore.CommitScoutChoice(true, false, 21) == ScoutChoiceSave.Saved,
                "Grant succeeds after lock is released");
            Directory.CreateDirectory(marker);
            try
            {
                using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                check(LauncherSettingsStore.CommitScoutChoice(false, false, 0) == ScoutChoiceSave.Failed &&
                    LauncherSettingsStore.Reload().Telemetry is { ConsentState: "declined", StarScoutChoicePending: false },
                    "When both writes fail, local collection remains disabled across reload without withdrawing another account");
            }
            finally { Directory.Delete(marker); }
            check(LauncherSettingsStore.CommitScoutChoice(false, false, 0) == ScoutChoiceSave.Saved,
                "In-memory withdrawal is recoverable");
        }
        finally
        {
            File.Delete(path);
            File.Delete(marker);
            LauncherSettingsStore.Reload();
        }
    }
}
