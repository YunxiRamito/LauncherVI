namespace LauncherVI;

// One window owns this handoff. It never retains selections, services or controls.
internal sealed class InterruptedExtras
{
    internal sealed record Build(string Id, string InstalledAt, string Sha256);
    internal sealed class Attempt(string key, Build build, int generation)
    {
        internal string Key { get; } = key;
        internal Build Target { get; } = build;
        internal int Generation { get; } = generation;
        internal bool Interrupted { get; set; }
    }

    private readonly Dictionary<string, Attempt> _attempts = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(string repo, string version, string path, string exe) =>
        string.Join('\0', repo, version, path.Replace('/', '\\').TrimEnd('\\'), exe);

    internal Attempt Begin(string repo, string version, string path, string exe, Build build, int generation)
    {
        string key = Key(repo, version, path, exe);
        var previous = _attempts.GetValueOrDefault(key);
        return _attempts[key] = new(key, build, generation)
        {
            Interrupted = previous is { Interrupted: true } && previous.Target == build
        };
    }

    internal Attempt? Retry(string repo, string version, string path, string exe, int generation) =>
        _attempts.TryGetValue(Key(repo, version, path, exe), out var attempt) &&
        attempt.Interrupted && attempt.Generation != generation ? attempt : null;

    internal bool Current(Attempt attempt) => ReferenceEquals(_attempts.GetValueOrDefault(attempt.Key), attempt);

    internal void Finish(Attempt? attempt, bool interrupted)
    {
        if (attempt is null || !Current(attempt)) return;
        if (interrupted) attempt.Interrupted = true;
        else _attempts.Remove(attempt.Key);
    }
}
