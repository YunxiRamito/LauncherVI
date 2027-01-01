namespace LauncherVI;

internal sealed class ScoutSummarySession(ModuleLifetime lifetime, Func<CancellationToken, Task<ScoutSnapshot?>> load,
    Func<bool> closed, Action status, Action<bool> render)
{
    private long _next;
    internal ScoutSnapshot? Data { get; private set; }
    internal bool Loading { get; private set; }
    internal bool Failed { get; private set; }
    private bool Closed => lifetime.Token.IsCancellationRequested || closed();

    internal void Reconnected(bool visible)
    {
        if (!Failed && Data?.FromCache != true) return;
        _next = 0;
        if (visible) Refresh();
    }

    internal void Refresh(bool force = false)
    {
        if (!Loading && !Closed && (force || Environment.TickCount64 >= _next))
            _ = lifetime.RunAsync("scout.refresh", RefreshAsync);
    }

    private async Task RefreshAsync()
    {
        Loading = true;
        bool hadData = Data != null;
        try
        {
            lifetime.TryRun("scout.status", status);
            if (Closed) return;
            ScoutSnapshot? result = null;
            await lifetime.RunAsync("scout.summary", async () => result = await load(lifetime.Token));
            if (Closed) return;
            Failed = result == null || (result.FromCache && Data != null && !(result.UpdatedAt > Data.UpdatedAt));
            if (!Failed) Data = result;
            _next = Environment.TickCount64 + (Failed || Data?.FromCache == true ? 30_000 : 300_000);
        }
        finally { Loading = false; }
        if (!Closed) render(hadData);
    }
}
