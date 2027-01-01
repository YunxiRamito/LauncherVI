using LauncherVI.Engine;

namespace LauncherVI;

// Read the current document on demand. A settings commit can replace the instance.
internal sealed record WindowSettings(Func<LauncherSettings> Read, Func<LauncherSettings> Reload,
    Func<Func<LauncherSettings, bool>, Action<LauncherSettings, LauncherSettings>, bool> TryCommit,
    Func<LauncherSettings, bool, bool> PersistSaveSelection, Func<string?> ReadDiskRevision)
{
    internal GameSettingsSession Game { get; } = new();

    // A folder picker or an on-disk probe can outlive the settings document it started from.
    internal Func<string, bool> CaptureDirectoryEdit(string input)
    {
        var owner = Current;
        string directory = owner.GameDir;
        return text => ReferenceEquals(owner, Current) && owner.GameDir == directory && text == input;
    }

    internal Func<bool> CaptureExtraReset(LauncherSettings owner, string repo)
    {
        var expected = owner.LaunchProfileFor(repo).Where(pair => RepositoryExtras.IsExtraPreferenceKey(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        bool Unchanged(LauncherSettings settings)
        {
            var profile = settings.LaunchProfileFor(repo);
            return expected.Count == profile.Keys.Count(RepositoryExtras.IsExtraPreferenceKey) &&
                expected.All(pair => profile.GetValueOrDefault(pair.Key) == pair.Value);
        }
        void Clear(LauncherSettings settings)
        {
            if (!settings.Ui.LaunchProfiles.TryGetValue(repo, out var profile)) return;
            foreach (string key in expected.Keys)
                if (!key.EndsWith("." + RepositoryExtras.ModsKey, StringComparison.OrdinalIgnoreCase)) profile.Remove(key);
            if (profile.Count == 0) settings.Ui.LaunchProfiles.Remove(repo);
        }
        return () => RepositoryExtras.HasChoices(expected) && TryCommit(draft =>
        {
            if (!ReferenceEquals(owner, Current) || !Unchanged(owner) || !Unchanged(draft)) return false;
            Clear(draft);
            return true;
        }, (live, _) => Clear(live));
    }

    internal bool SelectRepository(LauncherSettings owner, string? previousRepo, string previousVersion,
        string repo, string version) =>
        EditIfCurrent(owner, s => s.Ui.SelectedRepo == previousRepo && s.Ui.SelectedVersion == previousVersion,
            s => (s.Ui.SelectedRepo, s.Ui.SelectedVersion) = (repo, version));

    internal bool DismissNvidiaPrompt(LauncherSettings owner) =>
        EditIfCurrent(owner, s => !s.Launch.DismissNvidiaProfilePrompt, s => s.Launch.DismissNvidiaProfilePrompt = true);

    private bool EditIfCurrent(LauncherSettings owner, Func<LauncherSettings, bool> matches, Action<LauncherSettings> apply) =>
        TryCommit(draft =>
        {
            if (!ReferenceEquals(owner, Current) || !matches(owner) || !matches(draft)) return false;
            apply(draft);
            return true;
        }, (live, _) => apply(live));

    internal bool SkipModVersion(string id, string version) =>
        Edit(settings => settings.Updates.SkippedModVersions[id] = version);

    internal bool SetSlotNote(LauncherSettings owner, string key, string? previous, string note) =>
        EditSlot(owner, key, settings => settings.Saves.LocalSlotNotes, previous, note, note.Length == 0);

    internal bool SetReservedSlots(LauncherSettings owner, string scope, int previous, int mask) =>
        EditSlot(owner, scope, settings => settings.Saves.ReservedManualSlots, previous, mask, mask == 0);

    private bool EditSlot<T>(LauncherSettings owner, string key, Func<LauncherSettings, Dictionary<string, T>> values,
        T? previous, T value, bool clear)
    {
        bool Matches(LauncherSettings settings) =>
            EqualityComparer<T>.Default.Equals(values(settings).GetValueOrDefault(key), previous);
        void Apply(LauncherSettings settings)
        {
            if (clear) values(settings).Remove(key);
            else values(settings)[key] = value;
        }
        return EditIfCurrent(owner, Matches, Apply);
    }

    internal LaunchProfileChanges Profiles => new(TryCommit);
    internal LauncherSettings Current => Read();

    // Apply only deterministic field edits. The live document changes after persistence.
    internal bool SaveLanguage(string language) => Edit(settings => settings.Ui.Language = language);

    internal bool Edit(Action<LauncherSettings> apply) =>
        TryCommit(draft => { apply(draft); return true; }, (live, _) => apply(live));

    internal bool EditNotice<T>(NotificationSettings owner, Func<NotificationSettings, T> read,
        Action<NotificationSettings, T> write, T previous, T value) =>
        TryCommit(draft =>
        {
            if (!ReferenceEquals(owner, Current.Notifications) ||
                !EqualityComparer<T>.Default.Equals(read(owner), previous) ||
                !EqualityComparer<T>.Default.Equals(read(draft.Notifications), previous)) return false;
            write(draft.Notifications, value);
            return true;
        }, (live, _) => write(live.Notifications, value));

    internal bool SaveWelcome(LauncherSettings expected, IEnumerable<string> seen, bool complete = false)
    {
        if (!ReferenceEquals(expected, Current)) return false;
        var additions = seen.Except(expected.WelcomeSeen).ToArray();
        if (additions.Length == 0 && (!complete || !expected.WelcomePending)) return true;
        return TryCommit(draft =>
        {
            if (!ReferenceEquals(expected, Current)) return false;
            draft.WelcomeSeen.UnionWith(additions);
            if (complete) draft.WelcomePending = false;
            return true;
        }, (live, saved) =>
        {
            live.WelcomeSeen.UnionWith(saved.WelcomeSeen);
            live.WelcomePending = saved.WelcomePending;
        });
    }
}
