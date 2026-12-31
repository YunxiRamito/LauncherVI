using System.Runtime.CompilerServices;
using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

namespace LauncherVI;

// One in-flight refresh per login. Signing back in, even as the same user, gets a new gate.
internal sealed class AccountRenewal(
    Func<LauncherAccount?> account, Func<Snapshot> current, Func<bool> offline,
    Func<LauncherAccount, Snapshot, CancellationToken, Task<LauncherRenewalOutcome>> renew,
    Action<LauncherAccount, Snapshot, LauncherRenewalOutcome> publish,
    CancellationToken lifetime, TimeProvider clock)
{
    private sealed class Pending
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal long? LastRejection;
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
        var state = _logins.GetValue(expected.Login, static _ => new Pending());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, lifetime);
        var token = linked.Token;
        var wait = source switch
        {
            Source.Timer => TimeSpan.Zero,
            Source.Request => TimeSpan.FromSeconds(5),
            _ => Timeout.InfiniteTimeSpan
        };
        try
        {
            if (!await state.Gate.WaitAsync(wait, token).ConfigureAwait(false)) return false;
            try
            {
                var active = current();
                if (token.IsCancellationRequested || offline() || !expected.SameLogin(active) ||
                    active.Token is null || account() is not { } profile || profile.Uid != active.Uid)
                    return false;
                if (source == Source.Request && !ReferenceEquals(expected, active)) return true;
                if (source == Source.Plugin)
                {
                    if (!string.Equals(active.Token, failedToken, StringComparison.Ordinal)) return true;
                    long now = clock.GetTimestamp();
                    if (state.LastRejection is long previous &&
                        clock.GetElapsedTime(previous, now) < TimeSpan.FromSeconds(15)) return false;
                    state.LastRejection = now;
                }

                var result = await renew(profile, active, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || !active.SameLogin(current())) return false;
                if (result == LauncherRenewalOutcome.Renewed ||
                    (source != Source.Request && result == LauncherRenewalOutcome.Rejected))
                    publish(profile, active, result);
                return result == LauncherRenewalOutcome.Renewed;
            }
            finally { state.Gate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Engine.LauncherLog.Write("account", $"Renewal stopped ({error.GetType().Name})");
            return false;
        }
    }
}
