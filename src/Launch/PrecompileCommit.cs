using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class PrecompileCommit(WindowSettings access, LauncherSettings owner, InstalledPort port)
{
    private readonly LaunchTarget _target = LaunchTarget.From(port);
    private readonly bool _registered = owner.FindInstalled(port.Repo) != null;

    private readonly string _root = owner.EffectiveShaderDir;
    private readonly string _mode = owner.Precompile.CacheMode;

    private bool Matches(LauncherSettings settings) =>
        settings.Precompile.CacheMode == _mode &&
        string.Equals(settings.EffectiveShaderDir, _root, StringComparison.OrdinalIgnoreCase) &&
        (_registered ? _target.Matches(settings.FindInstalled(_target.Repo)) : settings.FindInstalled(_target.Repo) == null);

    internal bool Current => ReferenceEquals(owner, access.Current) && _target.Matches(port) && Matches(owner);

    internal bool CommitWithMarkers(Func<LauncherSettings, Action> record)
    {
        Action? publish = null;
        if (!Commit(draft => publish = record(draft))) return false;
        publish?.Invoke();
        return true;
    }

    internal bool Commit(Action<LauncherSettings> record)
    {
        string repo = _target.Repo;
        return access.TryCommit(draft =>
        {
            if (!Current || !Matches(draft)) return false;
            record(draft);
            return Current && draft.Precompile.Compiled.ContainsKey(repo);
        }, (live, saved) =>
        {
            live.Precompile.Compiled[repo] = saved.Precompile.Compiled[repo];
            if (saved.Precompile.PipelineWarm.TryGetValue(repo, out var warm))
                live.Precompile.PipelineWarm[repo] = warm;
            live.Stats.LastPrecompileAt = saved.Stats.LastPrecompileAt;
        });
    }
}
