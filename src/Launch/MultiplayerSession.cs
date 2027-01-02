using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LauncherVI;

internal sealed record MultiplayerView(Func<bool> Busy, Func<string> Language,
    Action SelectionChanged, Action<string?> Paint, Action<string> Error, Action Saved,
    Func<CancellationToken, Task> SignIn,
    Func<MultiplayerListing, MultiplayerApplication, bool, Func<bool>, CancellationToken, Task<bool>> Status,
    Func<MultiplayerListing, Func<bool>, CancellationToken, Task<string[]?>> Answers,
    Func<MultiplayerServer, CancellationToken, Task<bool>> Trust,
    Func<string, bool, CancellationToken, Task<MultiplayerSource?>> Source,
    Func<MultiplayerLaunch, Task> Launch);

internal sealed record MultiplayerClientAction(string Repo, LaunchTarget? Target, Func<bool> Current);

// The page owns directory requests and dialogs. An accepted launch outlives the page,
// but never outlives the login, network route, selected deployment or build it checked.
internal sealed class MultiplayerSession(ModuleLifetime lifetime, WindowNetwork network,
    Func<MultiplayerLogin> captureLogin, MultiplayerSetup setup, MultiplayerView view)
{
    private readonly MultiplayerStore _store = new();
    private CancellationTokenSource? _page;
    private CancellationTokenSource? _inspection;
    private CancellationTokenSource? _authorization;
    private MultiplayerProbe? _probe;
    private bool _official;
    internal bool Loading { get; private set; }
    // Browsing the official page must not replace the player's saved explorer selection.
    internal MultiplayerServer Target => _official
        ? Snapshot.Servers.FirstOrDefault(s => s.IsOfficial && s.Listing?.IsUrsa == true) ?? MultiplayerServer.Empty
        : Snapshot.Current;
    internal bool Contains(MultiplayerServer server) => Snapshot.Servers.Any(s => ReferenceEquals(s, server));
    internal bool Selected(string key) => key.Length != 0 && Snapshot.Selected == key && Target.Key == key;
    internal MultiplayerCatalog Snapshot => _store.Snapshot;
    internal MultiplayerEnvironmentResult? Result => _probe?.Result;
    internal string? ClientRepository => _probe?.Repository;
    internal bool ClientCurrent(string repo) => !PageToken.IsCancellationRequested && !Loading &&
        !network.ManualOffline && !network.NetworkToken.IsCancellationRequested &&
        _probe is { Repository: { } expected } probe && expected.Equals(repo, StringComparison.OrdinalIgnoreCase) &&
        probe.Current() && Labels().Action == "game";
    internal bool Working { get; private set; }
    internal bool Unavailable { get; private set; }
    internal CancellationToken PageToken => _page?.Token ?? new CancellationToken(true);

    internal MultiplayerPresence Presence(MultiplayerListing? listing)
    {
        if (Loading || PageToken.IsCancellationRequested) return new("checking", null);
        var presence = MultiplayerPresence.From(listing);
        // A failed directory request is distinct from a successful empty directory.
        // Preserve an announced maintenance window even when the player goes offline.
        if (!presence.Busy && (network.ManualOffline ||
            listing is null && Unavailable && Target == MultiplayerServer.Empty))
            return new("offline", null);
        return presence;
    }

    // Navigation to the launch screen ends the page but a pending handoff still
    // belongs to the account and server that requested it.
    private CancellationToken Authorization => (_authorization ??=
        CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)).Token;
    private void CancelAuthorization() => _ = lifetime.CancelOwnedAsync("multiplayer.authorization.cancel", ref _authorization);

    internal void AccountChanged()
    {
        CancelAuthorization();
        if (!PageToken.IsCancellationRequested) view.Paint(null);
    }

    internal MultiplayerClientAction? CaptureClientAction()
    {
        if (Loading || _probe is not { Repository: { Length: > 0 } repo } probe ||
            Labels().Action is not ("game" or "workshop") || !probe.Current()) return null;
        var page = PageToken;
        var server = Target;
        var route = network.NetworkToken;
        var login = server.Listing is null ? null : captureLogin();
        var authorization = login is null ? default : Authorization;
        // UI thread only. Deployment can legitimately replace the inspected registration.
        // Its owner checks the target; this guard tracks only the initiating session.
        bool Current() => page == PageToken && !page.IsCancellationRequested && ReferenceEquals(server, Target) &&
            server.Compatible(repo) && !network.ManualOffline && !route.IsCancellationRequested &&
            route == network.NetworkToken && !authorization.IsCancellationRequested && login?.Current != false;
        return Current() ? new(repo, probe.Target, Current) : null;
    }

    internal void Leave()
    {
        Loading = false;
        _probe = null;
        _ = lifetime.CancelOwnedAsync("multiplayer.check.cancel", ref _inspection);
        _ = lifetime.CancelOwnedAsync("multiplayer.page.cancel", ref _page);
    }

    internal void Enter()
    {
        if (Working || lifetime.Token.IsCancellationRequested) return;
        Leave();
        _page = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = _page.Token;
        _official = false;
        Loading = true;
        Unavailable = false;
        view.Paint(null);
        _ = lifetime.RunAsync("multiplayer.inspect", async () =>
        {
            try
            {
                bool loaded = await _store.UpdateAsync(null, token);
                token.ThrowIfCancellationRequested();
                await LoadDirectoryAsync(token);
                token.ThrowIfCancellationRequested();
                Loading = false;
                await InspectAsync(token);
                if (!loaded && !token.IsCancellationRequested) view.Error("saveFailed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { if (PageToken == token) Loading = false; }
        });
    }

    private async Task LoadDirectoryAsync(CancellationToken token)
    {
        var route = network.NetworkToken;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, route);
        MultiplayerListing[] items;
        bool failed = false;
        try
        {
            if (network.ManualOffline) throw new OperationCanceledException();
            items = await MultiplayerClient.DirectoryAsync(request.Token);
            if (route != network.NetworkToken || network.ManualOffline) throw new OperationCanceledException();
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or
            InvalidDataException or OperationCanceledException or InvalidOperationException)
        {
            items = [];
            failed = true;
        }
        token.ThrowIfCancellationRequested();
        Unavailable = failed;
        CancelAuthorization();
        _store.SetDirectory(items, view.Language());
    }

    internal async Task RefreshAsync(CancellationToken token)
    {
        view.Paint("checking");
        await LoadDirectoryAsync(token);
        await InspectAsync(token);
        if (Unavailable && !token.IsCancellationRequested) view.Error("unavailable");
    }

    internal async Task<bool> SaveAsync(Func<MultiplayerCatalog, MultiplayerCatalog> change, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (token != PageToken) return false;
        bool saved = await _store.UpdateAsync(change, token);
        token.ThrowIfCancellationRequested();
        if (!saved) { view.Error("saveFailed"); return false; }
        CancelAuthorization();
        view.Saved();
        await InspectAsync(token);
        token.ThrowIfCancellationRequested();
        return PageToken == token;
    }

    internal async Task<bool> SelectAsync(MultiplayerServer server, CancellationToken token)
    {
        if (!Contains(server) || _official && Target != server) return false;
        var route = network.NetworkToken;
        var login = server.Listing is { SupportsAccess: true } ? captureLogin() : null;
        bool signedIn = login?.Current == true;
        if (!await SaveAsync(s => s with { Selected = server.Key }, token)) return false;
        // A single click can persist a choice and continue to the join flow.
        // Do not continue that click under a different route or login generation.
        if (server.Listing is not null && (network.ManualOffline || route.IsCancellationRequested ||
            route != network.NetworkToken || login is not null && (signedIn ? !login.Current : captureLogin().Current)))
        {
            view.Error("recheck");
            return false;
        }
        // Current falls back to the first catalog entry when a key disappears.
        // Never let that fallback become the destination of an explicit join.
        return Selected(server.Key) && Target == server;
    }

    private async Task RecordAsync(string key)
    {
        if (!await _store.UpdateAsync(s => s.Servers.Any(item => item.Key == key)
            ? s with { LastLaunch = key } : s, lifetime.Token) && !lifetime.Token.IsCancellationRequested)
            view.Error("saveFailed");
    }

    internal void SelectView(bool official)
    {
        if (Working || PageToken.IsCancellationRequested || _official == official) return;
        CancelAuthorization();
        _official = official;
        Recheck();
    }

    internal void Recheck()
    {
        var token = PageToken;
        if (Loading || token.IsCancellationRequested) return;
        _ = lifetime.RunAsync("multiplayer.recheck", () => InspectAsync(token));
    }

    private async Task InspectAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _ = lifetime.CancelOwnedAsync("multiplayer.check.cancel", ref _inspection);
        var work = _inspection = CancellationTokenSource.CreateLinkedTokenSource(token);
        var check = work.Token;
        var server = Target;
        _probe = null;
        try
        {
            view.SelectionChanged();
            view.Paint(null);
            var probe = await setup.InspectAsync(server, check);
            token.ThrowIfCancellationRequested();
            if (work != _inspection || check.IsCancellationRequested || Target != server) return;
            _probe = probe.Current() ? probe : MultiplayerProbe.Retry;
            view.Paint(null);
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally
        {
            if (_inspection == work)
            {
                _inspection = null;
                work.Dispose();
            }
        }
    }

    // Presentation stays compact. Detailed actions still distinguish a game deployment,
    // a verified component install and a pack repair, each with its own safety checks.
    internal string PrimaryLabel => Labels().Action switch
    {
        "game" or "install" => "game",
        "workshop" when Result?.Issue == MultiplayerEnvironmentIssue.UrsaMissing => "game",
        "retry" when Result?.Issue == MultiplayerEnvironmentIssue.ExtraMods => "join",
        "switch" or "workshop" or "retry" or "unsupported" => "switch",
        "refresh" or "offline" => "serverOffline",
        "maintenance" or "paused" or "scheduled" => "maintenance",
        "notOpen" => "notOpen",
        "signIn" => "signIn",
        _ => "join"
    };

    internal bool PrimaryEnabled => !Loading && !Working && !PageToken.IsCancellationRequested &&
        Labels().Action is "game" or "install" or "switch" or "workshop" or "retry" or "signIn" or "join";

    internal async Task SignInAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var server = Target;
        if (token != PageToken || Labels().Action != "signIn") return;
        await view.SignIn(token);
        token.ThrowIfCancellationRequested();
        if (token == PageToken && ReferenceEquals(server, Target) && captureLogin().Current)
            await InspectAsync(token);
    }

    internal (string Action, string Status) Labels()
    {
        var server = Target;
        if (Result is null) return ("checking", "checking");
        if (server == MultiplayerServer.Empty) return ("refresh", Unavailable ? "unavailable" : _official ? "notListed" : "empty");
        if (network.ManualOffline && !MultiplayerPresence.From(server.Listing).Busy) return ("offline", "offline");
        if (server.Listing is { } listing)
        {
            if (!listing.SupportsAccess) return ("notOpen", "notOpen");
            if (!listing.Joinable) return (listing.EffectiveState, listing.EffectiveState);
            if (!listing.Supported) return ("unsupported", "unsupported");
            if (!captureLogin().Current) return ("signIn", listing.Access == "whitelist" ? "whitelist" : "login");
        }
        return EnvironmentLabels();
    }

    private (string Action, string Status) EnvironmentLabels() => Result?.Issue switch
    {
        null => ("checking", "checking"),
        MultiplayerEnvironmentIssue.None => ("join", "ready"),
        MultiplayerEnvironmentIssue.GameMissing => ("game", "supported"),
        MultiplayerEnvironmentIssue.SixMMissing => ("install", "six"),
        MultiplayerEnvironmentIssue.BuildMismatch => ("switch", "mismatch"),
        MultiplayerEnvironmentIssue.LegacyConflict => ("workshop", "legacy"),
        MultiplayerEnvironmentIssue.ExtraMods => ("retry", "fairPlay"),
        MultiplayerEnvironmentIssue.SixMInvalid or MultiplayerEnvironmentIssue.Inaccessible => ("retry", "unsafe"),
        _ => ("workshop", "ursa")
    };

    internal static string HttpError(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.Unauthorized => "relogin",
        HttpStatusCode.Forbidden => "denied",
        HttpStatusCode.Conflict or HttpStatusCode.NotFound => "changed",
        HttpStatusCode.TooManyRequests => "rateLimited",
        HttpStatusCode.NotImplemented => "notOpen",
        _ => "serviceError"
    };

    internal async Task RunAsync(string operation, Func<CancellationToken, Task> action, Action finished)
    {
        var token = PageToken;
        if (Working || Result == null || token.IsCancellationRequested) return;
        Working = true;
        void ShowError(string key) { if (!token.IsCancellationRequested) view.Error(key); }
        try
        {
            view.Paint(null);
            await lifetime.RunAsync("multiplayer." + operation, async () =>
            {
                try { await action(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (HttpRequestException e)
                {
                    ShowError(HttpError(e.StatusCode));
                    if (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) CancelAuthorization();
                    if (e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.Forbidden &&
                        !token.IsCancellationRequested)
                    {
                        await LoadDirectoryAsync(token);
                        await InspectAsync(token);
                    }
                }
                catch (Exception e) when (e is InvalidDataException or JsonException) { ShowError("changed"); }
                catch (MultiplayerInstallException e)
                {
                    ShowError(e.Failure switch
                    {
                        MultiplayerInstallFailure.InvalidPackage or MultiplayerInstallFailure.WrongBuild => "wrong",
                        MultiplayerInstallFailure.Conflict or MultiplayerInstallFailure.UnsafePath => "unsafe",
                        MultiplayerInstallFailure.RollbackFailed => "rollback",
                        MultiplayerInstallFailure.Busy => "busy",
                        MultiplayerInstallFailure.DownloadFailed => "network",
                        _ => "failed"
                    });
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException
                    or ArgumentException or System.Runtime.InteropServices.COMException or OperationCanceledException)
                {
                    ShowError(e is OperationCanceledException ? "recheck" : "failed");
                }
            });
        }
        finally
        {
            Working = false;
            if (!lifetime.Token.IsCancellationRequested) finished();
        }
    }

    internal async Task ShowAccessAsync(MultiplayerServer server, CancellationToken token)
    {
        // Details may show a different row. Only that exact, still-listed row may
        // submit an application. This path cannot authorize a join or change selection.
        bool Current() => token == PageToken && !token.IsCancellationRequested && Contains(server) &&
            (!_official || ReferenceEquals(server, Target));
        if (!Current() || server.Listing is not { Access: "whitelist" } listing) return;
        if (!captureLogin().Current) await view.SignIn(token);
        token.ThrowIfCancellationRequested();
        var login = captureLogin();
        if (login.Current && Current()) await AccessAsync(listing, login, false, token, Current);
    }

    private async Task<MultiplayerApplication?> AccessAsync(MultiplayerListing listing,
        MultiplayerLogin login, bool joining, CancellationToken token, Func<bool>? detailsCurrent = null)
    {
        var route = network.NetworkToken;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, route, Authorization);
        bool Current() => !request.IsCancellationRequested && !network.ManualOffline && route == network.NetworkToken &&
            login.Current && (joining ? ReferenceEquals(Target.Listing, listing) : detailsCurrent?.Invoke() == true);
        void Check() { if (!Current()) throw new OperationCanceledException(token); }
        Check();
        var state = await MultiplayerClient.ApplicationAsync(listing, null, login, request.Token);
        Check();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (joining && state.Approved(now)) return state;
        bool apply = listing.AcceptApplications && state.CanApply(now);
        if (!await view.Status(listing, state, apply, Current, request.Token) || !apply) return null;
        Check();
        if (await view.Answers(listing, Current, request.Token) is not { } answers) return null;
        Check();
        var result = await MultiplayerClient.ApplicationAsync(listing, answers, login, request.Token);
        Check();
        await view.Status(listing, result, false, Current, request.Token);
        return null;
    }

    private static bool RetryOnly(MultiplayerEnvironmentIssue? issue) => issue is
        MultiplayerEnvironmentIssue.ExtraMods or MultiplayerEnvironmentIssue.SixMInvalid or MultiplayerEnvironmentIssue.Inaccessible;

    internal async Task JoinAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var server = Target;
        if (network.ManualOffline || token != PageToken || server == MultiplayerServer.Empty ||
            server.Listing is { SupportsAccess: false } or { Joinable: false } or { Supported: false }) return;
        if (view.Busy()) { view.Error("busy"); return; }
        if (!Selected(server.Key))
        {
            // SelectAsync persists the server and replaces the probe. A retry is not consent to either select or join.
            if (RetryOnly(Result?.Issue)) { await InspectAsync(token); return; }
            if (!_official && Snapshot.Selected.Length != 0) { view.Error("changed"); return; }
            if (!await SelectAsync(server, token)) return;
            if (view.Busy()) { view.Error("busy"); return; }
        }
        if (_probe is not { Executable: not null } probe || !probe.Current() || RetryOnly(probe.Result.Issue))
        {
            await InspectAsync(token);
            return;
        }
        var login = server.Listing is null ? null : captureLogin();
        if (login is { Current: false }) { await SignInAsync(token); return; }
        var authorization = login is null ? default : Authorization;
        if (probe.Result.Issue is MultiplayerEnvironmentIssue.SixMMissing or MultiplayerEnvironmentIssue.BuildMismatch)
        {
            using var install = CancellationTokenSource.CreateLinkedTokenSource(token, authorization);
            await setup.InstallAsync(probe, server, view, () => login?.Current != false, install.Token);
            await InspectAsync(token);
            return;
        }
        if (!probe.Result.IsReady || probe.Result.Build is not int build || probe.Target is not { } target) return;
        if (server.Listing is null && !await view.Trust(server, token)) return;
        token.ThrowIfCancellationRequested();
        view.Paint("progress");
        var route = network.NetworkToken;
        MultiplayerApplication? approval = null;
        if (server.Listing is { Access: "whitelist" } restricted)
        {
            approval = await AccessAsync(restricted, login!, true, token);
            if (approval is null) return;
        }
        bool Current() => probe.Current() && Snapshot.Selected == server.Key && Snapshot.Current == server &&
            !authorization.IsCancellationRequested && login?.Current != false &&
            (approval == null || approval.Approved(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) &&
            (server.Listing == null || !network.ManualOffline && !route.IsCancellationRequested && route == network.NetworkToken);
        token.ThrowIfCancellationRequested();
        if (!Current() || view.Busy()) { view.Error("recheck"); await InspectAsync(token); return; }
        async Task<MultiplayerServer> ConnectAsync(CancellationToken cancellation)
        {
            if (server.Listing == null) return server;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation, route, authorization);
            return await MultiplayerClient.ConnectAsync(server, build, request.Token, login);
        }
        await view.Launch(new(server, target, probe.Executable, build, Current, ConnectAsync, () => RecordAsync(server.Key)));
    }
}
