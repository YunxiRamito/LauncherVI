using LauncherVI.Plugins;

namespace LauncherVI;

internal sealed class PluginLaunchHandoff
{
    // Keep the slot occupied even after the caller times out. A stuck observer cannot
    // accumulate another worker on every retry or block unrelated observers.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ILaunchHandoffObserver, byte>
        _active = new(ReferenceEqualityComparer.Instance);

    internal async Task<bool> ReleaseAsync(IEnumerable<ILaunchHandoffObserver> observers, int timeoutMs = 3000,
        CancellationToken cancellation = default)
    {
        // Share a deadline, never a plugin-facing token. A blocked cancellation callback
        // must not stop later observers receiving their own cancellation.
        cancellation.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeoutMs);
        var results = await Task.WhenAll(observers.Select(observer =>
            ReleaseOneAsync(observer, deadline.Token))).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return results.All(ok => ok);
    }

    private async Task<bool> ReleaseOneAsync(ILaunchHandoffObserver observer, CancellationToken deadline)
    {
        if (!_active.TryAdd(observer, 0)) return false;
        var stop = new CancellationTokenSource();
        var work = Task.Run(async () =>
        {
            try
            {
                deadline.ThrowIfCancellationRequested();
                return await observer.PrepareForGameLaunchAsync(stop.Token).ConfigureAwait(false);
            }
            catch (Exception) { return false; }
        });
        try
        {
            bool ok = await work.WaitAsync(deadline).ConfigureAwait(false);
            stop.Dispose();
            _active.TryRemove(observer, out _);
            return ok;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            _ = DrainAsync(observer, work, stop);
            return false;
        }
    }

    private async Task DrainAsync(ILaunchHandoffObserver observer, Task work, CancellationTokenSource stop)
    {
        try
        {
            try { await stop.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { /* An observer cannot veto the deadline. */ }
            await work.ConfigureAwait(false);
        }
        finally
        {
            stop.Dispose();
            _active.TryRemove(observer, out _);
        }
    }
}
