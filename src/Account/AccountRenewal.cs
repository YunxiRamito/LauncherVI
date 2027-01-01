using System.Runtime.CompilerServices;
using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

namespace LauncherVI;

// One in-flight refresh per login. Signing back in, even as the same user, gets a new gate.
internal sealed class AccountRenewal(
    Func<LauncherAccount?> account, Func<Snapshot> current, Func<bool> offline,
    Func<LauncherAccount, Snapshot, CancellationToken, Task<LauncherRenewalOutcome>> renew,
    Action<LauncherAccount, Snapshot, LauncherRenewalOutcome> publish,
    CancellationToken lifetime, TimeProvider clock, Func<CancellationToken> network)
{
    private sealed class Pending
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal (CancellationToken Network, long Timestamp)? LastRejection;
    }

    private readonly ConditionalWeakTable<object, Pending> _logins = new();
    private enum Source { Timer, Request, Plugin }

    internal Task<bool> ForRequestAsync(Snapshot session, CancellationToken token) =>
        RunAsync(Source.Request, session, null, token);

    internal Task<bool> ForPluginAsync(string failedToken, CancellationToken token) =>
        RunAsync(Source.Plugin, current(), failedToken, token);

    internal Task TickAsync() => RunAsync(Source.Timer, current(), null, default);

    private async Task<bool> RunAsync(Source source, Snapshot expected, string? failedToken, CancellationToken caller)
    {
        if (lifetime.IsCancellationRequested || caller.IsCancellationRequested || offline()) return false;
        var connection = network();
        var state = _logins.GetValue(expected.Login, static _ => new Pending());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, lifetime, connection);
        var token = linked.Token;
        var wait = source == Source.Timer ? TimeSpan.Zero : TimeSpan.FromSeconds(5);
        try
        {
            if (!await state.Gate.WaitAsync(wait, token).ConfigureAwait(false)) return false;
            Task<LauncherRenewalOutcome>? pending = null;
            try
            {
                var active = current();
                if (token.IsCancellationRequested || connection != network() || offline() || !expected.SameLogin(active) ||
                    active.Token is null || account() is not { } profile || profile.Uid != active.Uid)
                    return false;
                if (source == Source.Request && !ReferenceEquals(expected, active)) return true;
                if (source == Source.Plugin)
                {
                    if (!string.Equals(active.Token, failedToken, StringComparison.Ordinal)) return true;
                    long now = clock.GetTimestamp();
                    if (state.LastRejection is { } previous && previous.Network == connection &&
                        clock.GetElapsedTime(previous.Timestamp, now) < TimeSpan.FromSeconds(15)) return false;
                    state.LastRejection = (connection, now);
                }

                pending = renew(profile, active, token);
                var result = await pending.WaitAsync(token).ConfigureAwait(false);
                pending = null;
                var live = current();
                if (token.IsCancellationRequested || connection != network() || offline() ||
                    !active.SameLogin(live) || live.Token is null || account()?.Uid != live.Uid ||
                    (result == LauncherRenewalOutcome.Rejected && !ReferenceEquals(active, live))) return false;
                if (result == LauncherRenewalOutcome.Renewed ||
                    (source != Source.Request && result == LauncherRenewalOutcome.Rejected))
                    publish(profile, active, result);
                return result == LauncherRenewalOutcome.Renewed;
            }
            finally
            {
                if (pending == null) state.Gate.Release();
                else _ = DrainAsync(pending, state.Gate);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Engine.LauncherLog.Write("account", $"Renewal stopped ({error.GetType().Name})");
            return false;
        }
    }

    // The caller can leave before the transport. Keep the login gate until the transport settles.
    private static async Task DrainAsync(Task work, SemaphoreSlim gate)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception) { /* Already reported by the waiter or cancelled before delivery. */ }
        finally { gate.Release(); }
    }
}
