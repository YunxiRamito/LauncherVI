namespace LauncherVI;

// Dispatcher-owned. Only startup plays the intro. Switching packs retires the old scene.
internal sealed class LauncherSceneSync
{
    internal readonly record struct Selection(string? Signature, bool Covered, bool Playing);
    internal string? Applied { get; private set; }
    internal bool Deferred { get; private set; }
    private bool _running, _requested;

    internal static async Task PreviewAsync(Func<Task<bool>> show, Func<Task> close,
        Func<bool> current, CancellationToken token)
    {
        if (token.IsCancellationRequested || !current()) return;
        try
        {
            if (await show() && current())
                await Task.Delay(TimeSpan.FromSeconds(12), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!token.IsCancellationRequested && current()) await close();
        }
    }

    internal static string? Signature(LauncherThemePack? pack) =>
        pack is null ? null : $"{pack.Id}@{pack.RootPath}";

    internal void Initialize(LauncherThemePack? pack) => Applied = Signature(pack);

    private bool CanApply(Selection selection)
    {
        bool changed = selection.Signature != Applied;
        Deferred = changed && selection.Signature != null && selection.Covered;
        return changed && !Deferred;
    }

    internal async Task RefreshAsync(Func<Selection> read, Func<Task> hide, Action<Exception> report,
        CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        if (_running)
        {
            _requested = true;
            return;
        }

        _running = true;
        try
        {
            for (int attempt = 0; attempt < 2 && !token.IsCancellationRequested; attempt++)
            {
                _requested = false;
                var selection = read();
                if (!CanApply(selection)) return;
                if (selection.Playing)
                {
                    try { await hide(); }
                    catch (Exception error) when (_requested && attempt == 0 && !token.IsCancellationRequested
                        && error is not OperationCanceledException)
                    {
                        report(error);
                        continue;
                    }
                    if (token.IsCancellationRequested) return;
                    selection = read();
                    if (!CanApply(selection)) return;
                }
                Applied = selection.Signature;
                return;
            }
        }
        finally { _running = false; }
    }
}
