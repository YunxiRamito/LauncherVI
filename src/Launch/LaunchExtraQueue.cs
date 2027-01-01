using LauncherVI.Engine;

namespace LauncherVI;

internal static class LaunchExtraQueue
{
    // Workshop discovery can replace legacy component rows. Publish the whole replacement
    // only if the catalog finished and the same launch or settings page still owns it.
    internal static async Task<TCatalog?> IncludeWorkshopAsync<TItem, TCatalog>(List<TItem> entries,
        Func<List<TItem>, Task<TCatalog>> discover, Func<bool> current, Action<Exception> unavailable,
        CancellationToken token) where TCatalog : class
    {
        token.ThrowIfCancellationRequested();
        if (!current()) return null;
        var staged = new List<TItem>(entries);
        TCatalog catalog;
        try { catalog = await discover(staged); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            if (current()) unavailable(error);
            return null;
        }
        token.ThrowIfCancellationRequested();
        if (!current()) return null;
        entries.Clear();
        entries.AddRange(staged);
        return catalog;
    }

    // Transfer ownership to the download tasks only after every row has been registered.
    internal static List<(T Extra, string Target, LauncherUpdateCoordinator.UpdateTaskHandle Handle)> Register<T>(
        LauncherUpdateCoordinator coordinator, string repo, IEnumerable<(T Extra, string Target, string Title)> selected,
        string queued, CancellationToken token)
    {
        var queuedExtras = new List<(T Extra, string Target, LauncherUpdateCoordinator.UpdateTaskHandle Handle)>();
        try
        {
            foreach (var (extra, target, title) in selected)
            {
                token.ThrowIfCancellationRequested();
                var handle = coordinator.Track("extra", title, repo, repo, isUpdate: false, parent: token);
                queuedExtras.Add((extra, target, handle));
                handle.ReportQueued(queued);
            }
            return queuedExtras;
        }
        catch
        {
            foreach (var entry in queuedExtras) entry.Handle.Dispose();
            throw;
        }
    }
}
