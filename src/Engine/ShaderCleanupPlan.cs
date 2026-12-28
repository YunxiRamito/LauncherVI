using System.IO;

namespace LauncherVI.Engine;

/// <summary>One confirmation covers exactly one cache root, its users and their success marks.</summary>
internal sealed class ShaderCleanupPlan
{
    internal readonly record struct Target(string Repo, string Version);
    private readonly record struct Mark(string Repo, bool Pipeline, string Value);

    internal Target Active { get; }
    internal string Directory { get; }
    internal IReadOnlyList<Target> Affected { get; }
    private readonly string _selectedVersion;
    private readonly bool _isolated;
    private readonly bool _larp;
    private readonly Mark[] _marks;
    private readonly string[] _protected;

    private ShaderCleanupPlan(LauncherSettings settings, IReadOnlyList<InstalledBuild> builds)
    {
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo) || repo.Equals(LauncherLocalRepository.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException();

        Active = new(repo, LauncherPrecompile.InstalledVersionOf(settings, repo));
        _selectedVersion = settings.Ui.SelectedVersion;
        _isolated = settings.Precompile.CacheMode == "perPort";
        _larp = LauncherPipelineWarmup.IsLarpRepo(repo);
        Directory = CachePath(Active);

        HashSet<Target> targets = [Active];
        foreach (var (key, port) in settings.Installed)
            Include(new(key, port.Version));
        foreach (var build in builds)
            Include(new(build.Repo, build.Version));

        // Both formats start with "version|…". An old warm mark can point to a different
        // version than the currently deployed one, even for the same repository.
        List<Mark> marks = [];
        Collect(settings.Precompile.Compiled, pipeline: false);
        Collect(settings.Precompile.PipelineWarm, pipeline: true);
        _marks = marks.OrderBy(m => m.Repo, StringComparer.Ordinal).ThenBy(m => m.Pipeline).ToArray();
        Affected = targets.OrderByDescending(t => t == Active).ThenBy(t => t.Repo, StringComparer.Ordinal)
            .ThenBy(t => t.Version, StringComparer.Ordinal).ToList().AsReadOnly();

        _protected = [LauncherPaths.DataDir, AppContext.BaseDirectory, settings.GameDir, settings.EffectivePortsDir,
            LauncherPaths.SaveRootDir, LauncherSaves.ResolveSavesDir(settings),
            .. settings.Installed.Values.Select(port => port.PortDir), .. builds.Select(build => build.Directory)];

        string CachePath(Target target)
        {
            string path = LauncherPrecompile.ResolveCacheDir(settings, target.Repo, target.Version);
            // Reject traversal before normalization, just as Clear does on the original path.
            if (!Path.IsPathFullyQualified(path) || path.Split('/', '\\').Any(s => s is "." or ".."))
                throw new InvalidOperationException();
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }

        bool Include(Target target)
        {
            if (string.IsNullOrWhiteSpace(target.Repo) ||
                !Directory.Equals(CachePath(target), StringComparison.OrdinalIgnoreCase))
                return false;
            targets.Add(target);
            return true;
        }

        void Collect(Dictionary<string, string> records, bool pipeline)
        {
            foreach (var (key, value) in records)
            {
                int split = value.IndexOf('|');
                string version = split > 0 ? value[..split] : LauncherPrecompile.InstalledVersionOf(settings, key);
                if (Include(new(key, version)))
                    marks.Add(new(key, pipeline, value));
            }
        }
    }

    // Read the potentially large build inventory off-thread. Inspect mutable settings
    // and the AI permission callback on the caller's dispatcher.
    internal static async Task<ShaderCleanupPlan> CreateAsync(LauncherSettings settings) =>
        new(settings, await Task.Run(LauncherInstalledBuilds.ReadForRemoval));

    // Caller holds the exclusive port lease from before CreateAsync through mark invalidation.
    // A refreshed plan can veto deletion but must never supply a replacement target.
    internal async Task<LauncherShaderCleanup.Result?> ClearIfCurrentAsync(LauncherSettings original, Func<bool> canDelete)
    {
        var builds = await Task.Run(LauncherInstalledBuilds.ReadForRemoval);
        if (!canDelete()) throw new OperationCanceledException();
        if (original != LauncherSettingsStore.Current || original.Ui.SelectedRepo != Active.Repo)
            return null;
        var current = new ShaderCleanupPlan(original, builds);
        if (Active != current.Active || _selectedVersion != current._selectedVersion ||
            _isolated != current._isolated || _larp != current._larp ||
            !Directory.Equals(current.Directory, StringComparison.OrdinalIgnoreCase) ||
            !Affected.SequenceEqual(current.Affected) || !_marks.SequenceEqual(current._marks) ||
            original != LauncherSettingsStore.Current)
            return null;

        return await Task.Run(() => LauncherShaderCleanup.Clear(Directory, _larp,
            [.. _protected, .. current._protected]));
    }

    // Even partial deletion invalidates earlier successes. Never persist the pre-await
    // settings snapshot or erase a newer compilation that replaced one of these marks.
    internal bool InvalidateMarks()
    {
        if (_marks.Length == 0) return true;
        return LauncherSettingsStore.TryCommit(draft =>
        {
            RemoveConfirmed(draft);
            return true;
        }, (live, _) => RemoveConfirmed(live));

        void RemoveConfirmed(LauncherSettings settings)
        {
            foreach (var mark in _marks)
            {
                var records = mark.Pipeline ? settings.Precompile.PipelineWarm : settings.Precompile.Compiled;
                if (records.TryGetValue(mark.Repo, out var value) && value == mark.Value)
                    records.Remove(mark.Repo);
            }
        }
    }
}
