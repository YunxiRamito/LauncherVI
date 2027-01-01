using System.Runtime.CompilerServices;

namespace LauncherVI;

internal sealed partial class OnlineOperation
{
    static partial void CaptureSession(ref CancellationToken token) => token = LauncherOnlineStatus.NetworkToken;
    static partial void Publish(OnlineFeature feature, bool success, CancellationToken token)
    {
        if (success) LauncherOnlineStatus.Success(feature, token);
        else LauncherOnlineStatus.Failure(feature, token);
    }
}

internal enum OnlineMode { Normal, Limited, Offline }

internal sealed record OnlineStatusSnapshot(OnlineMode Mode, bool ManualOffline, bool DirectIp, IReadOnlyList<OnlineFeature> Failures)
{
    internal bool AccountsDisabled => DirectIp;
    // A proof created before IP mode must stay invalid even after a rapid return to a domain.
    internal long AccountRouteVersion { get; init; }
}

// One process-local owner. Each operation reports its final result after retries and source fallback.
// Operations that can outlive an offline/online transition should retain the original NetworkToken.
internal static partial class LauncherOnlineStatus
{
    private static readonly OnlineStatusTracker Tracker = new(TimeProvider.System);
    internal static OnlineStatusSnapshot Current => Tracker.Current;
    internal static bool ManualOffline => Current.ManualOffline;
    internal static bool AccountsDisabled => AccountRouting.AccountsDisabled;
    internal static OnlineStatusSnapshot AccountRouting
    {
        get
        {
            // Load the persisted selection even for requests made before the first site probe.
            _ = LauncherConnectionRuntime.SiteRouting;
            return Current;
        }
    }
    internal static CancellationToken NetworkToken => Tracker.NetworkToken;
    internal static IDisposable Subscribe(IObserver<CancellationToken> observer) =>
        new NetworkSessionSubscription(Tracker, observer);
    internal static event Action? Changed
    {
        add => Tracker.Changed += value;
        remove => Tracker.Changed -= value;
    }

    internal static void SetManualOffline(bool value) => Tracker.SetManualOffline(value);
    internal static void Success(OnlineFeature feature) => Tracker.Report(feature, failed: false);
    internal static void Success(OnlineFeature feature, CancellationToken networkToken) => Tracker.Report(feature, false, networkToken);
    internal static void Failure(OnlineFeature feature) => Tracker.Report(feature, failed: true);
    internal static void Failure(OnlineFeature feature, CancellationToken networkToken) => Tracker.Report(feature, true, networkToken);
    internal static void Clear(OnlineFeature feature) => Tracker.Report(feature, failed: false);
    internal static void SetDirectIp(bool value) => Tracker.Observe(null, value);
    internal static void ObserveRound(IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult> results) => Tracker.Observe(results);
    internal static void ObserveSite(LauncherConnectionRuntime.SiteSnapshot site) =>
        Tracker.Observe(site.Results, site.Decision.EffectiveSource == LauncherSiteSource.IpDirect);
    internal static void Tick() => Tracker.Tick();
    internal static bool TryBeginReconnect(bool immediate = false) => Tracker.TryBeginReconnect(immediate);
}

internal sealed class OnlineStatusTracker(TimeProvider clock)
{
    private static readonly TimeSpan MinimumDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(60);
    private long _lastReconnect;
    private readonly object _gate = new();
    private readonly Dictionary<OnlineFeature, (long First, bool Repeated)> _faults = new();
    // Settings changes reuse the previous result reference. Weak keys also ignore out-of-order
    // replays without retaining every probe result for the lifetime of the launcher.
    private readonly ConditionalWeakTable<IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult>, object> _rounds = new();
    private CancellationTokenSource? _network = new();
    private OnlineStatusSnapshot _current = new(OnlineMode.Normal, false, false, Array.Empty<OnlineFeature>());
    private bool _directIp;
    private int _missedRounds;

    internal OnlineStatusSnapshot Current => Volatile.Read(ref _current);
    internal CancellationToken NetworkToken
    {
        get { lock (_gate) return _network?.Token ?? new CancellationToken(canceled: true); }
    }
    internal event Action? Changed;

    internal void SetManualOffline(bool value)
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            if ((_network is null) == value) return;
            previous = _network;
            _network = value ? null : new CancellationTokenSource();
            // A request to reconnect isn't evidence of recovery. Keep confirmed
            // offline status until a fresh round actually reaches a website.
            if (_missedRounds < 2) _missedRounds = 0;
            if (value) _faults.Clear();
            Refresh();
        }
        // Cancellation can call user code synchronously, including code that reads status.
        if (previous is not null) _ = RetireAsync(previous);
        Notify();
    }

    private static async Task RetireAsync(CancellationTokenSource previous)
    {
        // CancelAsync marks the token immediately. Drain user callbacks away from the UI.
        try { await previous.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* A bad callback cannot roll back the switch. */ }
        finally { previous.Dispose(); }
    }

    private void Notify()
    {
        if (Changed is not { } listeners) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); }
            catch (Exception error)
            {
                try { System.Diagnostics.Trace.TraceWarning("Network status listener: {0}", error.GetType().Name); }
                catch (Exception) { /* Continue delivering even if diagnostics failed. */ }
            }
        }
    }

    internal void Report(OnlineFeature feature, bool failed, CancellationToken? networkToken = null)
    {
        lock (_gate)
        {
            if (_network is null || (networkToken.HasValue && networkToken.Value != _network.Token)) return;
            if (!failed)
                _faults.Remove(feature);
            else if (_faults.TryGetValue(feature, out var fault))
                _faults[feature] = (fault.First, true);
            else
                _faults[feature] = (clock.GetTimestamp(), false);
            if (!Refresh()) return;
        }
        Notify();
    }

    internal void Observe(IReadOnlyDictionary<LauncherSiteSource, LauncherProbeResult>? results, bool? directIp = null)
    {
        lock (_gate)
        {
            if (directIp.HasValue) _directIp = directIp.Value;
            if (results is not null && !_rounds.TryGetValue(results, out _))
            {
                _rounds.Add(results, _gate);
                if (_network is not null)
                {
                    if (LauncherSiteRoutes.AllRoutesUnreachable(results))
                        _missedRounds = Math.Min(2, _missedRounds + 1);
                    else if (_missedRounds < 2 || results.Values.Any(result =>
                        result.State == LauncherProbeState.Reachable || result.ReceivedResponse))
                        _missedRounds = 0;
                }
            }
            if (!Refresh()) return;
        }
        Notify();
    }

    // Count from entry into limited/automatic offline mode or the last attempt. Do not
    // queue missed retries after suspend, or let opening the flyout reset the clock.
    internal bool TryBeginReconnect(bool immediate = false)
    {
        lock (_gate)
        {
            if (_network is null || _current.Mode == OnlineMode.Normal) return false;
            long now = clock.GetTimestamp();
            if (!immediate && clock.GetElapsedTime(_lastReconnect, now) < ReconnectInterval) return false;
            _lastReconnect = now;
            return true;
        }
    }

    internal void Tick()
    {
        lock (_gate)
        {
            if (!Refresh()) return;
        }
        Notify();
    }

    // Called under _gate. Elapsed time is monotonic and independent from wall clock corrections.
    private bool Refresh()
    {
        long now = clock.GetTimestamp();
        OnlineFeature[] failures = _faults.Count == 0 ? [] : _faults
            .Where(pair => pair.Value.Repeated && clock.GetElapsedTime(pair.Value.First, now) >= MinimumDuration)
            .Select(pair => pair.Key).Order().ToArray();
        bool manual = _network is null;
        var mode = manual || _missedRounds >= 2 ? OnlineMode.Offline :
            _directIp || failures.Length != 0 ? OnlineMode.Limited : OnlineMode.Normal;
        if (!manual && mode != OnlineMode.Normal && (_current.Mode != mode || _current.ManualOffline))
            _lastReconnect = now;
        if (_current.Mode == mode && _current.ManualOffline == manual && _current.DirectIp == _directIp &&
            _current.Failures.SequenceEqual(failures)) return false;
        Volatile.Write(ref _current, new OnlineStatusSnapshot(mode, manual, _directIp, Array.AsReadOnly(failures))
        {
            AccountRouteVersion = _current.AccountRouteVersion + (_current.DirectIp != _directIp ? 1 : 0)
        });
        return true;
    }
}
