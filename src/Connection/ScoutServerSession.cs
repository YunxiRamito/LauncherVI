namespace LauncherVI;

internal sealed class ScoutServerSession(ModuleLifetime lifetime, Func<bool> visible, Action status, Action cards,
    Func<CancellationToken, Task<ScoutOnlineSnapshot?>> online,
    Func<CancellationToken, Task<Dictionary<string, ScoutServerMetrics>>> metrics)
{
    private CancellationTokenSource? _poll;
    internal ScoutOnlineSnapshot? Online { get; private set; }
    internal IReadOnlyDictionary<string, ScoutServerMetrics> Metrics { get; private set; } = new Dictionary<string, ScoutServerMetrics>();
    internal bool Loading { get; private set; }
    internal bool Checked { get; private set; }

    internal void Show(bool show, bool force = false)
    {
        if (show && !force && _poll != null) return;
        var previous = _poll;
        _poll = null;
        Loading = false;
        if (previous != null) _ = lifetime.ObserveAsync("servers.cancel", previous.CancelAsync());
        if (!show || lifetime.Token.IsCancellationRequested) return;
        _ = lifetime.RunAsync("PollServers", () => PollAsync(force));
    }

    private async Task PollAsync(bool force)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _poll = owner;
        bool Current() => _poll == owner && !owner.IsCancellationRequested && !lifetime.Token.IsCancellationRequested;
        try
        {
            while (Current())
            {
                if (visible())
                {
                    Loading = force || !Checked;
                    if (Loading) lifetime.TryRun("servers.status", status);
                    if (!Current()) return;
                    ScoutOnlineSnapshot? snapshot = null;
                    Dictionary<string, ScoutServerMetrics>? readings = null;
                    await Task.WhenAll(
                        lifetime.RunAsync("servers.online", async () => snapshot = await online(owner.Token)),
                        lifetime.RunAsync("servers.metrics", async () => readings = await metrics(owner.Token)));
                    if (!Current()) return;
                    Online = snapshot ?? (Online is { } last ? last with { FromCache = true } : null);
                    Metrics = readings ?? [];
                    Loading = false;
                    Checked = true;
                    force = false;
                    lifetime.TryRun("servers.status", status);
                    if (Current()) lifetime.TryRun("servers.cards", cards);
                }
                await Task.Delay(ScoutServers.RefreshInterval, owner.Token);
            }
        }
        finally
        {
            if (_poll == owner)
            {
                _poll = null;
                Loading = false;
            }
        }
    }
}
