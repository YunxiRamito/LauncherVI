namespace LauncherVI;

// A view may stop waiting without cancelling the download another view needs.
internal sealed class RepositoryIcons(
    Func<string, string, CancellationToken, Task<string>> download, CancellationToken lifetime, Func<string, string>? resolve = null)
{
    private readonly Dictionary<string, Task<string>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _slots = new(6, 6);

    internal async Task<string> SelectedAsync(string repo, string? logo, Func<bool> online, Func<bool> current)
    {
        string local = resolve == null ? "" : await Task.Run(() => resolve(repo), lifetime).WaitAsync(lifetime);
        lifetime.ThrowIfCancellationRequested();
        if (!current()) return "";
        if (local.Length != 0 || logo == null || !online()) return local;
        var downloaded = await LoadAsync(repo, logo, lifetime);
        return !lifetime.IsCancellationRequested && current() ? downloaded : "";
    }

    internal Task<string> LoadAsync(string repo, string logo, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<string>(token);
        lock (_pending)
        {
            if (lifetime.IsCancellationRequested) return Task.FromCanceled<string>(lifetime);
            if (!_pending.TryGetValue(repo, out var task))
                _pending.Add(repo, task = Task.Run(() => DownloadAsync(repo, logo)));
            return task.WaitAsync(token);
        }
    }

    private async Task<string> DownloadAsync(string repo, string logo)
    {
        try
        {
            await _slots.WaitAsync(lifetime).ConfigureAwait(false);
            try
            {
                lifetime.ThrowIfCancellationRequested();
                return await download(repo, logo, lifetime).ConfigureAwait(false);
            }
            finally { _slots.Release(); }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Keep the local symbol on failure. Next refresh can retry.
            return string.Empty;
        }
        finally { lock (_pending) _pending.Remove(repo); }
    }

    private CancellationTokenSource? _prefetch;
    private int _revision;

    internal void Stop(ModuleLifetime owner)
    {
        ++_revision;
        _ = owner.CancelOwnedAsync("icons.cancel", ref _prefetch);
    }

    internal async Task RefreshAsync(ModuleLifetime owner, IEnumerable<(string Repo, string Logo)> projects,
        string selected, Action<Action> enqueue, Action<string> display, Action refreshed)
    {
        Stop(owner);
        if (lifetime.IsCancellationRequested) return;
        var revision = _revision;
        var request = _prefetch = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && revision == _revision;
        try
        {
            await PrefetchAsync(projects, selected, path => enqueue(() =>
            {
                if (Current()) display(path);
            }), token);
            if (Current()) refreshed();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_prefetch == request)
            {
                _prefetch = null;
                request.Dispose();
            }
        }
    }

    private Task PrefetchAsync(IEnumerable<(string Repo, string Logo)> projects, string selected,
        Action<string> show, CancellationToken token)
    {
        var ordered = projects.Where(p => !string.IsNullOrWhiteSpace(p.Repo))
            .DistinctBy(p => p.Repo, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p => string.Equals(p.Repo, selected, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return Parallel.ForEachAsync(ordered, new ParallelOptions
        {
            CancellationToken = token, MaxDegreeOfParallelism = 6
        }, async (pair, cancellation) =>
        {
            string path = await LoadAsync(pair.Repo, pair.Logo, cancellation).ConfigureAwait(false);
            if (path.Length > 0 && !cancellation.IsCancellationRequested &&
                string.Equals(pair.Repo, selected, StringComparison.OrdinalIgnoreCase))
                show(path);
        });
    }
}
