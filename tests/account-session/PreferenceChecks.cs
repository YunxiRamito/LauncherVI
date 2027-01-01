using System.Net;
using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

namespace LauncherVI;

// The HTTP replies and settings card are simulated. The login, retry loop and coordinator are real.
internal sealed record LauncherAccountPreferenceSelection(string Color, string[]? RankTags);
internal sealed record LauncherAccountPreferencesResponse(string Color);
internal sealed record LauncherPreferenceSaveResponse(string Color);
internal sealed class LauncherAuthorizationUnavailableException : Exception;

internal static class LauncherAccountClient
{
    private static readonly Uri[] Origins = [new("https://first.invalid"), new("https://mirror.invalid")];
    internal static Snapshot CurrentSession { get; set; } = new(1, "test", null);
    internal static IReadOnlyList<Uri> ResolveAuthOrigins() => Origins;
    internal static string? AccessTokenFor(Snapshot login) =>
        !LauncherOnlineStatus.Current.AccountsDisabled && login.SameLogin(CurrentSession) ? CurrentSession.Token : null;
    internal static bool IsTransientAuthStatus(HttpStatusCode? status) =>
        status is null || (int)status.Value >= 500 || status.Value == HttpStatusCode.RequestTimeout;
    internal static Func<CancellationToken, Task<LauncherAccountPreferencesResponse>> Read { get; set; } =
        _ => Task.FromResult(new LauncherAccountPreferencesResponse("mint"));
    internal static Func<Uri, string, CancellationToken, Task<LauncherPreferenceSaveResponse>> Write { get; set; } =
        (_, color, _) => Task.FromResult(new LauncherPreferenceSaveResponse(color));
    internal static int Writes { get; set; }

    internal static async Task<LauncherAccountPreferencesResponse> GetPreferencesAsync(PreferenceSession session,
        CancellationToken token) => (await session.SendAsync(Origins, _ => Read(token), token)).Value;

    internal static async Task<LauncherPreferenceSaveResponse> SavePreferencesAsync(PreferenceSession session,
        string color, string[]? tags, CancellationToken token) =>
        (await session.SendAsync(Origins, origin =>
        {
            Writes++;
            return Write(origin, color, token);
        }, token)).Value;
}

internal enum OnlineMode { Normal, Limited, Offline }
internal sealed record OnlineStatusSnapshot(bool AccountsDisabled = false, long AccountRouteVersion = 0, bool ManualOffline = false, OnlineMode Mode = OnlineMode.Normal);

internal enum LauncherSiteSource { ViTop, ViCc }

internal static class LauncherConnectionRuntime
{
    internal static (LauncherSiteSource EffectiveSource, bool Automatic) SiteRouteDecision { get; set; }
}

internal static class LauncherOnlineStatus
{
    internal static OnlineStatusSnapshot Current { get; set; } = new();
    internal static OnlineStatusSnapshot AccountRouting => Current;
    internal static CancellationToken NetworkToken { get; set; }
}

internal static partial class PreferenceChecks
{
    private sealed class Clock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private sealed class Card(PreferenceAccess? access = null)
    {
        private readonly AccountPreferences _preferences = new(access ?? new(() => LauncherAccountClient.CurrentSession, () => LauncherOnlineStatus.AccountRouting,
                () => LauncherOnlineStatus.Current, () => LauncherOnlineStatus.NetworkToken,
                () => { var site = LauncherConnectionRuntime.SiteRouteDecision; return (site.EffectiveSource, site.Automatic); },
                LauncherAccountClient.GetPreferencesAsync, LauncherAccountClient.SavePreferencesAsync));
        internal bool Busy, Closed;
        internal int Refreshes, Renewals, Errors;
        internal string? Color;
        internal Action? Starting, Saved, Applying;
        internal AccountPreferences.Failure? Failure;

        internal Task Request(bool background = true, bool force = false, bool save = false, CancellationToken token = default) =>
            _preferences.RequestAsync(save ? new("rose", null) : null, background, force, false,
                () => !Closed, () => { Busy = true; Starting?.Invoke(); }, _ => Saved?.Invoke(),
                value => { Applying?.Invoke(); Color = value.Color; Busy = false; },
                failure => { Errors++; Failure = failure; Busy = false; },
                _ => { Renewals++; return Task.CompletedTask; }, () => Refreshes++, token);
    }

    private static TaskCompletionSource<LauncherAccountPreferencesResponse> DelayRead()
    {
        var pending = new TaskCompletionSource<LauncherAccountPreferencesResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        LauncherAccountClient.Read = _ => pending.Task;
        return pending;
    }

    private static async Task CheckCenterAsync(Action<bool, string> Check)
    {
        var login = new Snapshot(11, "test", null);
        var route = new OnlineStatusSnapshot();
        var access = new PreferenceAccess(() => login, () => route, () => route, () => default, () => default,
            (_, _) => throw new Exception(), (_, _, _, _) => throw new Exception());
        var target = new Uri("https://center.invalid");
        var first = new TaskCompletionSource<Uri>();
        var second = new TaskCompletionSource<Uri>();
        var opened = new TaskCompletionSource<bool>();
        int requests = 0, launches = 0;
        var center = new PersonalCenter(access, (_, _, _) => ++requests switch
        {
            1 => first.Task, 2 => second.Task, _ => Task.FromResult(target)
        }, _ => { launches++; return opened.Task; });
        Task<PersonalCenter.Result> Open() => center.OpenAsync("en", () => 11, default);
        var old = Open();
        login = new Snapshot(11, "new", null);
        var next = Open();
        first.SetResult(target);
        Check(await old == PersonalCenter.Result.Ignored && launches == 0, "old browser request");
        Check(await Open() == PersonalCenter.Result.Ignored && requests == 2, "old finally released new request");
        second.SetResult(target);
        Check(launches == 1, "current login opens browser");
        route = new(AccountRouteVersion: 1);
        opened.SetException(new InvalidOperationException());
        Check(await next == PersonalCenter.Result.Ignored, "old browser error reached new route");
        opened = new();
        opened.SetResult(false);
        Check(await Open() == PersonalCenter.Result.Failed, "current browser failure hidden");
        opened = new();
        opened.SetResult(true);
        Check(await Open() == PersonalCenter.Result.Opened, "browser retry blocked");
        using var stop = new CancellationTokenSource();
        opened = new();
        var closing = center.OpenAsync("en", () => 11, stop.Token);
        stop.Cancel();
        opened.SetResult(false);
        Check(await closing == PersonalCenter.Result.Ignored, "browser failure after close");
    }
    internal static async Task RunAsync()
    {
        var failures = new List<string>();
        void Check(bool ok, string message)
        {
            Console.WriteLine((ok ? "PASS" : "FAIL") + " preferences " + message);
            if (!ok) failures.Add(message);
        }

        await CheckCenterAsync(Check);

        foreach (bool switchRoute in new[] { true, false })
        foreach (bool replaceFirst in new[] { true, false })
        {
            var left = new Snapshot(21, "left", null);
            var right = new Snapshot(22, "right", null);
            var pendingPair = new TaskCompletionSource<LauncherAccountPreferencesResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var leftRoute = new OnlineStatusSnapshot();
            var rightRoute = new OnlineStatusSnapshot();
            Card Create(Func<Snapshot> session, Func<OnlineStatusSnapshot> route) =>
                new(new PreferenceAccess(session, route, route, () => default, () => default,
                    (_, _) => pendingPair.Task, (_, _, _, _) => throw new Exception()));
            var first = Create(() => left, () => leftRoute);
            var second = Create(() => right, () => rightRoute);
            var both = Task.WhenAll(first.Request(), second.Request());
            if (switchRoute && replaceFirst) leftRoute = new(AccountRouteVersion: 1);
            else if (switchRoute) rightRoute = new(AccountRouteVersion: 1);
            else if (replaceFirst) left = new Snapshot(21, "replacement", null);
            else right = new Snapshot(22, "replacement", null);
            pendingPair.SetResult(new("blue"));
            await both;
            Check((replaceFirst ? first : second).Color == null && (replaceFirst ? second : first).Color == "blue",
                $"isolated preference clients reject stale result first={replaceFirst} route={switchRoute}");
        }

        var clock = new Clock();
        var requests = new PreferenceRequests(clock);
        foreach (bool open in new[] { true, false })
        {
            requests.MarkFetched();
            int ttl = open ? 10 : 120;
            clock.Seconds += ttl - 1;
            Check(requests.Begin(true, false, open) is null, $"cached before {ttl}s");
            clock.Seconds++;
            var read = requests.Begin(true, false, open);
            Check(read is not null && !requests.End(read), $"ready at {ttl}s");
        }

        var card = new Card();
        await card.Request();
        var login = LauncherAccountClient.CurrentSession.Login;
        LauncherAccountClient.CurrentSession = new(1, "renewed", null, login);
        LauncherAccountClient.Read = _ => Task.FromResult(new LauncherAccountPreferencesResponse("rose"));
        await card.Request();
        Check(card.Color == "mint", "same-login renewal preserves the cache");
        LauncherAccountClient.CurrentSession = new(1, "new-login", null);
        await card.Request();
        Check(card.Color == "rose", "signing back into the same UID gets its own cache");

        card = new();
        var pending = DelayRead();
        var original = card.Request();
        await card.Request(force: true);
        LauncherAccountClient.CurrentSession = new(2, "other-account", null);
        LauncherAccountClient.Read = _ => Task.FromResult(new LauncherAccountPreferencesResponse("sky"));
        await card.Request();
        Check(card.Color == "sky", "another account can refresh before a stale request completes");
        pending.SetResult(new("old"));
        await original;
        Check(card.Color == "sky" && card.Refreshes == 0, "old read and queued refresh cannot reach a later login");

        card = new();
        pending = DelayRead();
        original = card.Request(background: false);
        await card.Request(force: true);
        LauncherOnlineStatus.Current = new(true, 1);
        pending.SetResult(new("old"));
        await original;
        Check(!card.Busy && card.Color is null && card.Refreshes == 0, "disabled route releases the card and pending refresh");
        LauncherOnlineStatus.Current = new(false, 2);

        card = new();
        pending = DelayRead();
        original = card.Request();
        LauncherOnlineStatus.Current = new(true, 3);
        LauncherOnlineStatus.Current = new(false, 4);
        pending.SetResult(new("old"));
        await original;
        Check(card.Color is null, "returning from a disabled route cannot validate the original result");

        card = new();
        using var stop = new CancellationTokenSource();
        pending = DelayRead();
        original = card.Request(background: false, token: stop.Token);
        stop.Cancel();
        pending.SetResult(new("late"));
        await original;
        Check(!card.Busy && card.Color is null && card.Failure == AccountPreferences.Failure.Interrupted,
            "cancelled foreground request releases its own card without a false failure");

        card = new();
        using var network = new CancellationTokenSource();
        LauncherOnlineStatus.NetworkToken = network.Token;
        CancellationToken transport = default;
        pending = DelayRead();
        LauncherAccountClient.Read = token => { transport = token; return pending.Task; };
        original = card.Request(background: false);
        network.Cancel();
        LauncherOnlineStatus.NetworkToken = default;
        Check(transport.IsCancellationRequested, "disconnect cancels the in-flight transport");
        pending.SetResult(new("old"));
        await original;
        Check(!card.Busy && card.Color is null, "reconnection cannot revive the old transport result");

        card = new();
        pending = DelayRead();
        original = card.Request(background: false);
        var later = DelayRead();
        var saving = card.Request(background: false, save: true);
        await card.Request(force: true);
        await card.Request(force: true);
        pending.SetResult(new("old"));
        await original;
        Check(card.Busy && card.Errors == 0 && card.Color is null, "old GET cannot release or overwrite an active save");
        later.SetResult(new("rose"));
        await saving;
        Check(!card.Busy && card.Color == "rose" && card.Refreshes == 1, "save completes and coalesces forced refreshes");

        card = new();
        pending = DelayRead();
        original = card.Request(background: false);
        LauncherOnlineStatus.Current = new(false, 6);
        later = DelayRead();
        var next = card.Request();
        Check(!card.Busy && card.Failure == AccountPreferences.Failure.Interrupted,
            "new route releases an old foreground lease before the replacement GET completes");
        later.SetResult(new("sky"));
        await next;
        pending.SetResult(new("stale"));
        await original;
        Check(card.Color == "sky" && card.Errors == 1, "old route cannot release the new card twice");

        card = new();
        int reads = 0;
        LauncherAccountClient.Read = _ => { reads++; return Task.FromResult(new LauncherAccountPreferencesResponse("sky")); };
        card.Saved = () => LauncherAccountClient.CurrentSession = new(3, "switched-in-notification", null);
        await card.Request(background: false, save: true);
        Check(reads == 0 && card.Color is null, "save notification cannot issue a GET for the next account");
        card = new();
        LauncherAccountClient.CurrentSession = new(3, null, null);
        int before = LauncherAccountClient.Writes;
        await card.Request(background: false, save: true);
        Check(LauncherAccountClient.Writes == before && !card.Busy, "no save without a credential");

        card = new();
        LauncherAccountClient.CurrentSession = new(4, "test", null);
        var fault = new InvalidOperationException("presentation failed");
        card.Applying = () => throw fault;
        bool observed = false;
        try { await card.Request(); }
        catch (InvalidOperationException error) when (ReferenceEquals(error, fault)) { observed = true; }
        card.Applying = null;
        await card.Request();
        Check(observed && card.Color == "sky", "presentation fault reaches Core without starting a fresh cache interval");

        card = new();
        card.Starting = () => throw fault;
        observed = false;
        try { await card.Request(background: false); }
        catch (InvalidOperationException error) when (ReferenceEquals(error, fault)) { observed = true; }
        Check(observed && !card.Busy && card.Errors == 1, "initial presentation fault releases the card");
        card.Starting = null;
        await card.Request(background: false);
        Check(card.Color == "sky" && !card.Busy, "the next load still runs");

        card = new();
        await card.Request();
        LauncherAccountClient.Read = _ => Task.FromException<LauncherAccountPreferencesResponse>(new HttpRequestException());
        await card.Request(background: false, save: true);
        Check(!card.Busy && card.Failure == AccountPreferences.Failure.Load,
            "failed read-back after accepted PUT does not report a rejected save");
        LauncherAccountClient.Read = _ => Task.FromResult(new LauncherAccountPreferencesResponse("rose"));
        await card.Request();
        Check(card.Color == "rose", "accepted PUT invalidates the previous TTL even when read-back fails");

        card = new();
        pending = DelayRead();
        original = card.Request();
        LauncherAccountClient.CurrentSession = new(4, "rotated", null, LauncherAccountClient.CurrentSession.Login);
        pending.SetException(new HttpRequestException("expired", null, HttpStatusCode.Unauthorized));
        await original;
        Check(card.Renewals == 0, "a stale 401 cannot reject a rotated credential");
        await card.Request();
        Check(card.Renewals == 1, "the current 401 still requests renewal");

        card = new();
        pending = DelayRead();
        original = card.Request(background: false);
        await card.Request(force: true);
        card.Closed = true;
        pending.SetResult(new("late"));
        await original;
        Check(card.Refreshes == 0 && card.Errors == 0 && card.Color is null, "closed card receives no late callbacks");

        card = new();
        pending = DelayRead();
        original = card.Request();
        await card.Request(force: true);
        LauncherAccountClient.CurrentSession = new(0, null, null);
        pending.SetException(new HttpRequestException("revoked", null, HttpStatusCode.Unauthorized));
        await original;
        Check(card.Renewals == 0 && card.Refreshes == 0 && card.Color is null,
            "revocation drops both queued work and a late rejection");

        await CheckWritesAsync(Check);
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(", ", failures));
    }
}
