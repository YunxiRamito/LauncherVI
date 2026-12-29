namespace LauncherVI.Engine;

// Capture the destination when an editor opens. A delayed edit may still belong
// to a different repository, or to an override that no longer exists.
internal readonly record struct LaunchParameterTarget(string Repo, bool Independent)
{
    internal static LaunchParameterTarget Selected(LauncherSettings settings) =>
        new(settings.Ui.SelectedRepo, settings.HasRepoParamsOverride(settings.Ui.SelectedRepo));
}

// Serialized by the window's scout-sync semaphore. A receipt is only valid for
// the same account and the same consent object, never across a reload or refusal.
internal sealed class ScoutSyncReceipt
{
    private (TelemetrySettings Choice, long Uid, Action<TelemetrySettings> Apply)? _pending;

    internal bool Record(TelemetrySettings choice, long uid, Action<TelemetrySettings> apply)
    {
        _pending = (choice, uid, apply);
        return Retry(choice, uid);
    }

    internal bool Retry(TelemetrySettings choice, long uid)
    {
        if (_pending is not { } receipt) return true;
        if (ReferenceEquals(receipt.Choice, choice) && receipt.Uid == uid &&
            !LauncherSettingsChanges.EditScoutSync(choice, receipt.Apply)) return false;
        _pending = null;
        return true;
    }
}

internal static class LauncherSettingsChanges
{
    // Slot preferences must not persist unrelated edits still pending in the UI.
    internal static bool SetSlotNote(LauncherSettings owner, string key, string? previous, string note) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (!ReferenceEquals(owner, LauncherSettingsStore.Current) ||
                owner.Saves.LocalSlotNotes.GetValueOrDefault(key) != previous ||
                draft.Saves.LocalSlotNotes.GetValueOrDefault(key) != previous) return false;
            if (note.Length == 0) draft.Saves.LocalSlotNotes.Remove(key);
            else draft.Saves.LocalSlotNotes[key] = note;
            return true;
        }, (live, draft) => live.Saves.LocalSlotNotes = draft.Saves.LocalSlotNotes);

    internal static bool SetReservedSlots(LauncherSettings owner, string scope, int previous, int mask) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (!ReferenceEquals(owner, LauncherSettingsStore.Current) ||
                owner.Saves.ReservedManualSlots.GetValueOrDefault(scope) != previous ||
                draft.Saves.ReservedManualSlots.GetValueOrDefault(scope) != previous) return false;
            if (mask == 0) draft.Saves.ReservedManualSlots.Remove(scope);
            else draft.Saves.ReservedManualSlots[scope] = mask;
            return true;
        }, (live, draft) => live.Saves.ReservedManualSlots = draft.Saves.ReservedManualSlots);

    internal static bool EditParameters(LaunchParameterTarget target, Func<LaunchParamsSettings, bool> edit) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (draft.HasRepoParamsOverride(target.Repo) != target.Independent ||
                !edit(draft.EffectiveParamsFor(target.Repo))) return false;
            draft.SyncParamsToLaunchProfile(target.Repo);
            return true;
        }, (live, draft) => PublishParameters(live, draft, target.Repo));

    internal static bool SaveCustomRepository(string repo, string version, string? executable,
        string[] arguments, bool passThrough, Dictionary<string, string> environment) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            draft.Ui.SelectedRepo = repo;
            draft.Ui.SelectedVersion = version;
            if (executable != null)
            {
                draft.Ui.CustomRepositoryExecutable = executable;
                draft.Ui.CustomRepositoryArguments = arguments;
                draft.Ui.CustomRepositoryPassLaunchParams = passThrough;
                draft.Ui.CustomRepositoryEnvironment = new(environment, StringComparer.OrdinalIgnoreCase);
            }
            return true;
        }, (live, draft) =>
        {
            live.Ui.SelectedRepo = draft.Ui.SelectedRepo;
            live.Ui.SelectedVersion = draft.Ui.SelectedVersion;
            if (executable == null) return;
            live.Ui.CustomRepositoryExecutable = draft.Ui.CustomRepositoryExecutable;
            live.Ui.CustomRepositoryArguments = draft.Ui.CustomRepositoryArguments;
            live.Ui.CustomRepositoryPassLaunchParams = draft.Ui.CustomRepositoryPassLaunchParams;
            live.Ui.CustomRepositoryEnvironment = draft.Ui.CustomRepositoryEnvironment;
        });

    internal static bool EditExtras(string repo, Action<Dictionary<string, string>> change) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            var values = new Dictionary<string, string>(draft.LaunchProfileFor(repo), StringComparer.OrdinalIgnoreCase);
            change(values);
            draft.SaveLaunchProfile(repo, values);
            return true;
        }, (live, draft) => live.SaveLaunchProfile(repo, draft.LaunchProfileFor(repo)));

    internal static bool SetOverride(string repo, bool enabled) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            draft.SetRepoParamsOverride(repo, enabled);
            return draft.HasRepoParamsOverride(repo) == enabled && draft.RepoParams.Count <= 64;
        }, (live, draft) => PublishParameters(live, draft, repo));

    internal static bool SaveLaunchProfile(string repo, IReadOnlyDictionary<string, string> values) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            var merged = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in draft.LaunchProfileFor(repo))
                if (entry.Key.StartsWith(RepositoryExtras.StateKeyPrefix, StringComparison.OrdinalIgnoreCase))
                    merged[entry.Key] = entry.Value;
            draft.SaveLaunchProfile(repo, merged);
            draft.SyncLaunchProfileToParams(repo);
            return true;
        }, (live, draft) => PublishParameters(live, draft, repo));

    private static void PublishParameters(LauncherSettings live, LauncherSettings draft, string repo)
    {
        if (draft.HasRepoParamsOverride(repo))
            live.RepoParams[repo.Trim()] = draft.EffectiveParamsFor(repo);
        else
        {
            live.RepoParams.Remove(repo.Trim());
            live.Params = draft.Params;
        }
        live.SaveLaunchProfile(repo, draft.LaunchProfileFor(repo));
    }

    internal static bool EditProfile(string repo, Action<LauncherSettings> edit, bool markPrompted = false,
        bool? overrideSource = null) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (overrideSource.HasValue && draft.HasRepoParamsOverride(repo) != overrideSource.Value) return false;
            edit(draft);
            if (markPrompted) draft.MarkPortProfilePrompted(repo);
            return draft.PortProfileValues.Count <= 64 && draft.PortProfileValuesFor(repo).Count <= 256 &&
                draft.Ui.PortProfilePromptedRepos.Count <= 128;
        }, (live, draft) =>
        {
            if (draft.PortProfileValues.TryGetValue(repo, out var values))
                live.PortProfileValues[repo] = values;
            else live.PortProfileValues.Remove(repo);
            if (markPrompted) live.MarkPortProfilePrompted(repo);
            if (overrideSource.HasValue)
            {
                if (!draft.Launch.Rdna4DisableUpscalerRepos.Contains(repo))
                    live.Launch.Rdna4DisableUpscalerRepos.Remove(repo);
                live.EffectiveParamsFor(repo).ExtraSets = draft.EffectiveParamsFor(repo).ExtraSets;
            }
        });

    internal static bool SetProfileValue(string repo, string key, string? value) =>
        EditProfile(repo, draft => draft.SetPortProfileValue(repo, key, value));

    internal static bool EditScoutSync(TelemetrySettings expected, Action<TelemetrySettings> edit) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (!ReferenceEquals(LauncherSettingsStore.Current.Telemetry, expected) || draft.Telemetry != expected)
                return false;
            edit(draft.Telemetry);
            return true;
        }, (live, draft) => live.Telemetry = draft.Telemetry);
}
