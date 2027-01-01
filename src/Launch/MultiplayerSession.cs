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

// The page owns directory requests and dialogs. An accepted launch outlives the page,
// but never outlives the login, network route, selected deployment or build it checked.
internal sealed class MultiplayerSession(ModuleLifetime lifetime, WindowNetwork network,
    Func<MultiplayerLogin> captureLogin, MultiplayerSetup setup, MultiplayerView view)
{
    private readonly MultiplayerStore _store = new();
    private CancellationTokenSource? _page;
    private MultiplayerProbe? _probe;
    internal MultiplayerCatalog Snapshot => _store.Snapshot;
    internal MultiplayerEnvironmentResult? Result => _probe?.Result;
    internal bool Working { get; private set; }
    internal bool Unavailable { get; private set; }
    internal CancellationToken PageToken => _page?.Token ?? new CancellationToken(true);

    internal void Leave()
    {
        var page = _page;
        _page = null;
        page?.Cancel();
        page?.Dispose();
    }

    internal void Enter()
    {
        if (Working || lifetime.Token.IsCancellationRequested) return;
        Leave();
        _page = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = _page.Token;
        _probe = null;
        view.Paint(null);
        _ = lifetime.RunAsync("multiplayer.inspect", async () =>
        {
            try
            {
                bool loaded = await _store.UpdateAsync(null, token);
                token.ThrowIfCancellationRequested();
                await LoadDirectoryAsync(token);
                await InspectAsync(token);
                if (!loaded && !token.IsCancellationRequested) view.Error("saveFailed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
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
        _store.SetDirectory(items, view.Language());
    }

    internal async Task RefreshAsync(CancellationToken token)
    {
        view.Paint("checking");
        await LoadDirectoryAsync(token);
        await InspectAsync(token);
        if (Unavailable && !token.IsCancellationRequested) view.Error("unavailable");
    }

    internal async Task SaveAsync(Func<MultiplayerCatalog, MultiplayerCatalog> change, CancellationToken token)
    {
        bool saved = await _store.UpdateAsync(change, token);
        token.ThrowIfCancellationRequested();
        if (!saved) { view.Error("saveFailed"); return; }
        view.Saved();
        await InspectAsync(token);
    }

    private async Task RecordAsync(string key)
    {
        if (!await _store.UpdateAsync(s => s.Servers.Any(item => item.Key == key)
            ? s with { LastLaunch = key } : s, lifetime.Token) && !lifetime.Token.IsCancellationRequested)
            view.Error("saveFailed");
    }

    private async Task InspectAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var server = Snapshot.Current;
        _probe = null;
        view.SelectionChanged();
        view.Paint(null);
        var probe = await setup.InspectAsync(server, token);
        token.ThrowIfCancellationRequested();
        _probe = probe.Current() ? probe : MultiplayerProbe.Retry;
        view.Paint(null);
    }

    internal (string Action, string Status) Labels()
    {
        var server = Snapshot.Current;
        if (Result is null) return ("checking", "checking");
        if (server == MultiplayerServer.Empty) return ("refresh", Unavailable ? "unavailable" : "empty");
        if (server.Listing is { } listing)
        {
            if (!listing.Joinable) return (listing.EffectiveState, listing.EffectiveState);
            if (!listing.Supported) return ("unsupported", "unsupported");
            if (listing.Access != "public" && !captureLogin().Current)
                return ("signIn", listing.Access);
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
        MultiplayerEnvironmentIssue.SixMInvalid or MultiplayerEnvironmentIssue.Inaccessible => ("retry", "unsafe"),
        _ => ("workshop", "ursa")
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
                    ShowError(e.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "login",
                        HttpStatusCode.Forbidden => "denied",
                        HttpStatusCode.Conflict or HttpStatusCode.NotFound => "changed",
                        _ => "unavailable"
                    });
                    if (e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound && !token.IsCancellationRequested)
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

    internal async Task ShowAccessAsync(MultiplayerListing listing, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!captureLogin().Current) await view.SignIn(token);
        token.ThrowIfCancellationRequested();
        var login = captureLogin();
        if (login.Current) await AccessAsync(listing, login, false, token);
    }

    private async Task<MultiplayerApplication?> AccessAsync(MultiplayerListing listing,
        MultiplayerLogin login, bool joining, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, network.NetworkToken);
        bool Current() => !request.IsCancellationRequested && login.Current && Snapshot.Current.Listing == listing;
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

    internal async Task JoinAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var server = Snapshot.Current;
        if (server.Listing is { Joinable: false } or { Supported: false }) return;
        if (_probe is not { Executable: not null } probe || !probe.Current() ||
            probe.Result.Issue is MultiplayerEnvironmentIssue.SixMInvalid or MultiplayerEnvironmentIssue.Inaccessible)
        {
            await InspectAsync(token);
            return;
        }
        if (view.Busy()) { view.Error("busy"); return; }
        var login = server.Listing is { Access: not "public" } ? captureLogin() : null;
        if (login is { Current: false }) { await view.SignIn(token); return; }
        if (probe.Result.Issue is MultiplayerEnvironmentIssue.SixMMissing or MultiplayerEnvironmentIssue.BuildMismatch)
        {
            await setup.InstallAsync(probe, server, view, () => login?.Current != false, token);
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
        bool Current() => probe.Current() && Snapshot.Current == server && login?.Current != false &&
            (approval == null || approval.Approved(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) &&
            (server.Listing == null || !network.ManualOffline && !route.IsCancellationRequested && route == network.NetworkToken);
        token.ThrowIfCancellationRequested();
        if (!Current() || view.Busy()) { view.Error("recheck"); await InspectAsync(token); return; }
        async Task<MultiplayerServer> ConnectAsync(CancellationToken cancellation)
        {
            if (server.Listing == null) return server;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation, route);
            return await MultiplayerClient.ConnectAsync(server, build, request.Token, login);
        }
        await view.Launch(new(server, target, probe.Executable, build, Current, ConnectAsync, () => RecordAsync(server.Key)));
    }
}
