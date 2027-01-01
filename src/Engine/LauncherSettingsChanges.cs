namespace LauncherVI.Engine;

// Capture the destination when an editor opens. A delayed edit may still belong
// to a different repository, or to an override that no longer exists.
internal readonly record struct LaunchParameterTarget(string Repo, bool Independent)
{
    internal static LaunchParameterTarget Selected(LauncherSettings settings) =>
        new(settings.Ui.SelectedRepo, settings.HasRepoParamsOverride(settings.Ui.SelectedRepo));
}

// Only compare fields the dialog will overwrite. A catalog selection leaves the local profile intact.
internal sealed class CustomRepositoryBaseline(UiSettings ui)
{
    private readonly string _repo = ui.SelectedRepo;
    private readonly string _version = ui.SelectedVersion;
    private readonly string _executable = ui.CustomRepositoryExecutable;
    private readonly string[] _arguments = [.. ui.CustomRepositoryArguments];
    private readonly bool _passThrough = ui.CustomRepositoryPassLaunchParams;
    private readonly Dictionary<string, string> _environment = new(ui.CustomRepositoryEnvironment, StringComparer.OrdinalIgnoreCase);

    internal bool Matches(UiSettings current, bool local) =>
        current.SelectedRepo == _repo && current.SelectedVersion == _version &&
        (!local || (current.CustomRepositoryExecutable == _executable &&
            current.CustomRepositoryPassLaunchParams == _passThrough &&
            current.CustomRepositoryArguments.SequenceEqual(_arguments) &&
            current.CustomRepositoryEnvironment.Count == _environment.Count &&
            current.CustomRepositoryEnvironment.All(pair =>
                _environment.TryGetValue(pair.Key, out var value) && value == pair.Value)));
}

// Serialized by the window's scout-sync semaphore. A receipt is only valid for
// the same account and the same consent object, never across a reload or refusal.
internal sealed class ScoutSyncReceipt(Func<TelemetrySettings, Action<TelemetrySettings>, bool> commit)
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
            !commit(choice, receipt.Apply)) return false;
        _pending = null;
        return true;
    }
}

internal static class LauncherSettingsChanges
{
    internal static bool SelectGameDirectory(LauncherSettings owner, string? path) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (!ReferenceEquals(owner, LauncherSettingsStore.Current) ||
                (owner.GameDir, owner.GameExe, owner.DeployRoot, owner.ShaderRoot) !=
                (draft.GameDir, draft.GameExe, draft.DeployRoot, draft.ShaderRoot)) return false;
            draft.SetGameDirectory(path);
            return true;
        }, (live, draft) => live.SetGameDirectory(draft.GameDir));

    internal static bool SetPrecompileUnsupported(LauncherSettings expected, string repo, string version, bool unsupported)
    {
        void Apply(LauncherSettings settings)
        {
            if (unsupported) settings.MarkPrecompileUnsupported(repo, version);
            else settings.Precompile.Unsupported.Remove(repo);
        }
        return LauncherSettingsStore.TryCommit(draft =>
        {
            if (!ReferenceEquals(expected, LauncherSettingsStore.Current) || repo.Length == 0 || version.Length == 0 ||
                expected.Precompile.Unsupported.GetValueOrDefault(repo) != draft.Precompile.Unsupported.GetValueOrDefault(repo) ||
                (!unsupported && !draft.IsPrecompileUnsupported(repo, version))) return false;
            Apply(draft);
            return true;
        }, (live, _) => Apply(live));
    }

    internal static bool MarkPipelineWarmed(LauncherSettings expected, string repo, string version, string directory) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (!ReferenceEquals(expected, LauncherSettingsStore.Current) || repo.Length == 0 || version.Length == 0)
                return false;
            draft.MarkPipelineWarmed(repo, version, directory);
            return true;
        }, (live, saved) => live.Precompile.PipelineWarm[repo] = saved.Precompile.PipelineWarm[repo]);

    // The save engine already stages the selection and rolls it back if persistence fails.
    internal static bool PersistSaveSelection(LauncherSettings expected, bool directoryOnly) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (!ReferenceEquals(expected, LauncherSettingsStore.Current)) return false;
            var selection = expected.Saves;
            if (directoryOnly)
            {
                draft.Saves.Dir = selection.Dir;
                return true;
            }
            draft.Saves.Profile = selection.Profile;
            draft.Saves.ActiveSlot = selection.ActiveSlot;
            draft.Saves.ActiveSlots = new(selection.ActiveSlots, StringComparer.OrdinalIgnoreCase);
            draft.Saves.PendingSlotSources = new(selection.PendingSlotSources, StringComparer.OrdinalIgnoreCase);
            draft.Saves.PendingSlotActivations = new(selection.PendingSlotActivations, StringComparer.OrdinalIgnoreCase);
            return true;
        }, static (_, _) => { });

    private static bool EditUpdatePreference(Action<UpdateSettings> apply) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            apply(draft.Updates);
            return true;
        }, (live, _) => apply(live.Updates));

    internal static bool SetUpdateMode(string mode) => EditUpdatePreference(updates =>
    {
        updates.Mode = UpdateSettings.NormalizeMode(mode);
        updates.IndependentMode = true;
    });

    internal static bool SetUpdateSource(bool autoProbe, string source) => EditUpdatePreference(updates =>
    {
        updates.AutoProbeSource = autoProbe;
        updates.PreferredSource = UpdateSettings.NormalizePreferredSource(source);
    });

    internal static bool SkipLauncherVersion(string version) =>
        EditUpdatePreference(updates => updates.SkippedTag = version.Trim());

    internal static bool SaveCustomRepository(CustomRepositoryBaseline baseline, string repo, string version, string? executable,
        string[] arguments, bool passThrough, Dictionary<string, string> environment) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            bool local = executable != null;
            if (!baseline.Matches(LauncherSettingsStore.Current.Ui, local) || !baseline.Matches(draft.Ui, local))
                return false;
            draft.Ui.SelectedRepo = repo;
            draft.Ui.SelectedVersion = version;
            if (executable != null)
            {
                draft.Ui.CustomRepositoryExecutable = executable;
                draft.Ui.CustomRepositoryArguments = [.. arguments];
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

    internal static bool EditScoutSync(TelemetrySettings expected, Action<TelemetrySettings> edit) =>
        LauncherSettingsStore.TryCommit(draft =>
        {
            if (!ReferenceEquals(LauncherSettingsStore.Current.Telemetry, expected) || draft.Telemetry != expected)
                return false;
            edit(draft.Telemetry);
            return true;
        }, (live, draft) => live.Telemetry = draft.Telemetry);
}

internal sealed class LaunchProfileChanges(
    Func<Func<LauncherSettings, bool>, Action<LauncherSettings, LauncherSettings>, bool> commit)
{
    internal bool EditParameters(LaunchParameterTarget target, Func<LaunchParamsSettings, bool> edit) =>
        commit(draft =>
        {
            if (draft.HasRepoParamsOverride(target.Repo) != target.Independent ||
                !edit(draft.EffectiveParamsFor(target.Repo))) return false;
            draft.SyncParamsToLaunchProfile(target.Repo);
            return true;
        }, (live, draft) => PublishParameters(live, draft, target.Repo));

    internal bool SetOverride(string repo, bool enabled) =>
        commit(draft =>
        {
            draft.SetRepoParamsOverride(repo, enabled);
            return draft.HasRepoParamsOverride(repo) == enabled && draft.RepoParams.Count <= 64;
        }, (live, draft) => PublishParameters(live, draft, repo));

    internal bool SaveLaunchProfile(string repo, IReadOnlyDictionary<string, string> values) =>
        commit(draft =>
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

    internal bool EditProfile(string repo, Action<LauncherSettings> edit, bool markPrompted = false,
        bool? overrideSource = null) =>
        commit(draft =>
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

    internal bool SetProfileValue(string repo, string key, string? value) =>
        EditProfile(repo, draft => draft.SetPortProfileValue(repo, key, value));
}
