namespace LauncherVI;

internal enum RepositoryExtrasDialogAction { Interrupted, DownloadSelected, SkipAllTemporary }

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
        internal bool Settled { get; set; }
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

    // Deployment and preflight can visit the same list twice in a single launch. An
    // interrupted dialog is deferred as a whole, without recording per-item skips.
    internal bool Deferred(string repo, string version, string path, string exe, Build build, int generation) =>
        _attempts.TryGetValue(Key(repo, version, path, exe), out var attempt) && attempt.Settled &&
        attempt.Interrupted && attempt.Generation == generation && attempt.Target == build;

    internal Attempt? Retry(string repo, string version, string path, string exe, int generation) =>
        _attempts.TryGetValue(Key(repo, version, path, exe), out var attempt) &&
        attempt.Interrupted && attempt.Generation != generation ? attempt : null;

    internal bool Current(Attempt attempt) => ReferenceEquals(_attempts.GetValueOrDefault(attempt.Key), attempt);

    internal bool Matches(Attempt attempt, Build current)
    {
        if (!Current(attempt)) return false;
        if (attempt.Target == current) return true;
        _attempts.Remove(attempt.Key);
        return false;
    }

    internal async Task<T?> AskAsync<T>(Attempt? attempt, Func<Task<T?>> show,
        Func<T, RepositoryExtrasDialogAction> action, Func<bool> current, Action<Exception> fault,
        CancellationToken token) where T : class
    {
        bool Active() => current() && (attempt == null || !attempt.Settled && Current(attempt));
        bool submitted = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!Active()) return null;
            T? result;
            try { result = await show(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                token.ThrowIfCancellationRequested();
                if (Active()) fault(error);
                return null;
            }
            token.ThrowIfCancellationRequested();
            if (!Active() || result is null || action(result) is not
                (RepositoryExtrasDialogAction.DownloadSelected or RepositoryExtrasDialogAction.SkipAllTemporary)) return null;
            submitted = true;
            return result;
        }
        finally
        {
            // The caller verifies ownership once more before applying a submitted choice.
            if (!submitted) Finish(attempt, interrupted: true);
        }
    }

    internal void Finish(Attempt? attempt, bool interrupted)
    {
        if (attempt is null || attempt.Settled || !Current(attempt)) return;
        attempt.Settled = true;
        if (interrupted) attempt.Interrupted = true;
        else _attempts.Remove(attempt.Key);
    }
}
