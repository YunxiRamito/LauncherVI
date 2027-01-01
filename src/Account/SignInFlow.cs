using System.ComponentModel;
using System.Runtime.InteropServices;
using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

namespace LauncherVI;

internal sealed record RestoredAccount(LauncherAccount Profile, Snapshot Session);

internal sealed class SignInFlow(Func<Snapshot> session, Func<CancellationToken> network,
    Func<bool> disabled, Func<LauncherSignInCallback, CancellationToken, Action<Uri>,
        Task<(LauncherAccount Account, Snapshot Session)>> signIn,
    Func<Uri, Task<bool>> open, Func<Snapshot, Task> revoke,
    Func<Action, CancellationToken, Task<RestoredAccount?>> restore)
{
    private SignInAttempt? _attempt;
    private Uri? _page;
    private Uri? _opening;
    internal bool Busy => _attempt != null;
    internal Task CancelAsync() => _attempt?.CancelAsync() ?? Task.CompletedTask;
    internal Task SignOutAsync(Snapshot expected) => revoke(expected);

    private CancellationTokenSource? _restore;
    internal bool Restoring => _restore is { IsCancellationRequested: false };

    internal async Task RestoreAsync(CancellationToken lifetime, Func<bool> signedOut,
        Action restoring, Action<LauncherAccount> remember, Func<LauncherAccount, Snapshot, CancellationToken, Task> apply)
    {
        if (_restore != null || Busy || lifetime.IsCancellationRequested || !signedOut()) return;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _restore = pending;
        try
        {
            var result = await restore(restoring, pending.Token);
            if (result == null || pending.IsCancellationRequested || Busy || !signedOut()) return;
            if (result.Session.Token == null)
            {
                if (ReferenceEquals(result.Session, session())) remember(result.Profile);
            }
            else if (result.Session.SameLogin(session()))
                await apply(result.Profile, result.Session, pending.Token);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        finally { _restore = null; }
    }

    private static async Task CancelRestoreAsync(CancellationTokenSource pending)
    {
        try { await pending.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* A failed cancellation listener cannot block interactive login. */ }
    }

    internal async Task<bool?> OpenAsync()
    {
        var attempt = _attempt;
        if (attempt is null || attempt.IsCancellationRequested || disabled() ||
            _page is not { } page || ReferenceEquals(_opening, page)) return null;

        _opening = page;
        bool opened;
        try { opened = await open(page); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or
            UnauthorizedAccessException or COMException or OperationCanceledException) { opened = false; }
        finally
        {
            if (_attempt == attempt && ReferenceEquals(_opening, page)) _opening = null;
        }
        return _attempt == attempt && !attempt.IsCancellationRequested && !disabled() &&
            ReferenceEquals(_page, page) ? opened : null;
    }

    internal async Task RunAsync(LauncherSignInCallback callback, CancellationToken lifetime,
        Func<Action, bool> dispatch, Action connecting, Action pageReady,
        Func<LauncherAccount, Snapshot, CancellationToken, Task> apply,
        Action<SignInFailure?> failed, Action<Func<Task>> scheduleRevoke)
    {
        var connection = network();
        if (Busy || lifetime.IsCancellationRequested || connection.IsCancellationRequested || disabled()) return;
        using var attempt = new SignInAttempt(lifetime, connection);
        _attempt = attempt;
        if (_restore is { } pending) _ = CancelRestoreAsync(pending);
        Snapshot? exchanged = null;
        bool Connected() => !lifetime.IsCancellationRequested && !connection.IsCancellationRequested
            && connection == network() && !disabled();
        try
        {
            connecting();
            attempt.Token.ThrowIfCancellationRequested();
            var result = await signIn(callback, attempt.Token, uri =>
            {
                if (!dispatch(() =>
                {
                    if (_attempt != attempt || exchanged != null || attempt.IsCancellationRequested || !Connected()) return;
                    _page = uri;
                    pageReady();
                })) throw new InvalidOperationException("The launcher dispatcher is shutting down.");
            });
            exchanged = result.Session;
            _page = null;
            attempt.Token.ThrowIfCancellationRequested();
            if (Connected() && exchanged.SameLogin(session()))
                await apply(result.Account, exchanged, attempt.Token);
        }
        catch (OperationCanceledException)
        {
            if (exchanged != null && Connected() && exchanged.SameLogin(session()))
                scheduleRevoke(() => revoke(exchanged));
            if (!lifetime.IsCancellationRequested)
                failed(attempt.TimedOut && Connected() ? SignInFailure.From(new TimeoutException()) : null);
        }
        catch (Exception error) when (SignInFailure.From(error) is { } failure)
        {
            if (!lifetime.IsCancellationRequested) failed(Connected() && !attempt.IsCancellationRequested ? failure : null);
        }
        finally
        {
            _attempt = null;
            _page = _opening = null;
        }
    }
}
