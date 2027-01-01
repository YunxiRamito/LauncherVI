namespace LauncherVI;

// Dispatcher-owned state. A route can change without changing the overall mode.
internal sealed class OnlineTransitions
{
    private long? _route;
    internal OnlineMode? Mode { get; private set; }

    internal void Apply(ModuleManager modules, OnlineStatusSnapshot status, Action account,
        Action reconnect, Action presence, Action warning)
    {
        if (modules.Stopping) return;
        bool routeChanged = _route.HasValue && _route != status.AccountRouteVersion;
        var previous = Mode;
        _route = status.AccountRouteVersion;
        Mode = status.Mode;

        if (routeChanged) modules.Account.TryRun("account.route", account);
        if (previous == status.Mode) return;
        if (previous == OnlineMode.Offline)
            modules.Account.TryRun("account.scout.reconnect", reconnect);
        modules.Account.TryRun("account.presence", presence);
        modules.Connection.TryRun("connection.warning", warning);
    }
}

internal sealed class OnlineRecheck(Func<OnlineStatusSnapshot> read, Func<CancellationToken> session,
    Action<bool> offline, Func<bool, bool> begin, Func<CancellationToken, Task> probe)
{
    internal bool Busy { get; private set; }
    internal bool StayOffline()
    {
        if (Busy || read().Mode != OnlineMode.Offline) return false;
        offline(true);
        return true;
    }

    internal async Task RunAsync(ModuleManager modules, bool manual, Action refresh, Action preferences, Func<Task> presence)
    {
        if (Busy || modules.Stopping || (!manual && !begin(false))) return;
        Busy = true;
        try
        {
            modules.Connection.TryRun("network.busy", refresh);
            if (modules.Stopping) return;
            if (manual)
            {
                if (read().ManualOffline) offline(false);
                begin(true);
            }
            var network = session();
            bool Active() => !modules.Stopping && !network.IsCancellationRequested && network == session()
                && !read().ManualOffline;
            if (!Active()) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(network, modules.Connection.Token);
            await probe(linked.Token);
            if (!Active() || read().Mode == OnlineMode.Offline) return;
            modules.Account.TryRun("account.reconnect.preferences", preferences);
            if (Active()) await modules.Account.RunAsync("account.reconnect.presence", presence);
        }
        finally
        {
            Busy = false;
            modules.Connection.TryRun("network.idle", refresh);
        }
    }
}

internal sealed class WindowNetwork(OnlineStatusTracker tracker, Func<OnlineStatusSnapshot> routing)
{
    internal LauncherConnectionRuntime.SiteSnapshot Routes => LauncherConnectionRuntime.SiteRouting;
    internal Task<bool> ProbeAsync(CancellationToken token, bool force = false) =>
        LauncherConnectionRuntime.RecheckSiteRoutesAsync(token, force);
    internal void ReloadRoutes() => LauncherConnectionRuntime.Reload();
    internal System.Net.Http.HttpClient PublicClient =>
        LauncherConnectionHttp.GetSharedClient(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
    internal System.Net.Http.HttpMessageHandler CreateHandler(LauncherNetworkScope scope) =>
        OnlineOperation.Guard(LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, scope));
#if DEBUG
    internal void PublishFixture(Dictionary<LauncherSiteSource, LauncherProbeResult> results) =>
        LauncherConnectionRuntime.PublishSiteProbeResults(LauncherConnectionRuntime.Settings, results);
#endif
    internal OnlineStatusSnapshot Current => tracker.Current;
    internal CancellationToken NetworkToken => tracker.NetworkToken;
    internal bool ManualOffline => Current.ManualOffline;
    internal bool AccountsDisabled => routing().AccountsDisabled;
    internal void Tick() => tracker.Tick();
    internal void Clear(OnlineFeature feature) => tracker.Report(feature, false);
    internal void Success(OnlineFeature feature, CancellationToken token) => tracker.Report(feature, false, token);
    internal void Failure(OnlineFeature feature, CancellationToken token) => tracker.Report(feature, true, token);

    internal void Subscribe(ModuleLifetime lifetime, Action changed)
    {
        _ = routing();
        void Receive()
        {
            if (!lifetime.Token.IsCancellationRequested) changed();
        }
        tracker.Changed += Receive;
        lifetime.OnClose("network.subscription", () => tracker.Changed -= Receive);
    }
}

internal static partial class LauncherOnlineStatus
{
    internal static WindowNetwork ForWindow() => new(Tracker, () => AccountRouting);
}
