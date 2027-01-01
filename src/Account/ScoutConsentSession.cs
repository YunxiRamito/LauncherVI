using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class ScoutConsentSession(ModuleLifetime lifetime, ScoutSettingsWrites writes, WindowAccount identity,
    Func<TelemetrySettings> read, Func<long> accountId, Func<bool> closed, Action<bool> display, Action refresh,
    Action failed, Func<bool, ScoutChoiceSave, Func<bool>, Task<bool>> prompt)
{
    private int _scoutEpoch;
    private readonly SemaphoreSlim _scoutSync = new(1, 1);
    private readonly ScoutSyncReceipt _scoutReceipt = new(writes.EditScoutSync);
    private CancellationTokenSource? _activeScoutGrant;
    private bool Closed => lifetime.Token.IsCancellationRequested || closed();
    internal int Epoch => Volatile.Read(ref _scoutEpoch);

    internal Task ReportInstallAsync() =>
        LauncherTelemetryClient.ReportInstallAsync(LauncherBuildInfo.DisplayVersion, lifetime.Token);

    internal async Task<LauncherTelemetryClient.ScoutTotals?> ReadTotalsAsync()
    {
        if (Closed) return null;
        var totals = await LauncherTelemetryClient.FetchStarScoutTotalsAsync(lifetime.Token);
        return Closed ? null : totals;
    }

    internal void Initialize()
    {
        lifetime.OnClose("telemetry.withdrawal", () => writes.RetryScoutWithdrawal());
        if (writes.RetryScoutWithdrawal() != ScoutChoiceSave.Saved)
            _ = lifetime.RunAsync("scout.retry", () => RetryScoutWithdrawalAsync(Epoch));
    }

    internal async Task ChooseAsync(bool accepted, bool initialPrompt)
    {
        // A run spanning any change of consent is never uploaded, even after quick off/on.
        int epoch = Interlocked.Increment(ref _scoutEpoch);
        long uid = accountId();
        var owner = identity.LoginIdentity;
        bool Current() => !Closed && epoch == Epoch && uid == accountId() && ReferenceEquals(owner, identity.LoginIdentity);
        if (_activeScoutGrant is { } grant)
            _ = lifetime.ObserveAsync("scout.cancel", grant.CancelAsync());
        bool retry = false;
        while (Current())
        {
            var result = retry && !accepted
                ? writes.RetryScoutWithdrawal()
                : writes.CommitScoutChoice(accepted, initialPrompt, uid);
            if (!Current()) return;
            lifetime.TryRun("scout.display", () => display(read().ConsentState == "accepted"));
            if (!Current()) return;
            if (result == ScoutChoiceSave.Saved)
            {
                await SyncAsync();
                return;
            }

            // Do not wait for local write access before sending an account withdrawal.
            if (!accepted && !retry) _ = lifetime.RunAsync("scout.sync", () => SyncAsync());
            if (!retry) _ = lifetime.RunAsync("scout.retry", () => RetryScoutWithdrawalAsync(epoch));
            retry = true;
            if (!Current() || !await prompt(accepted, result, Current)) return;
        }
    }

    private async Task RetryScoutWithdrawalAsync(int epoch)
    {
        try
        {
            for (int seconds = 5; !Closed && epoch == Epoch; seconds = Math.Min(60, seconds * 2))
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), lifetime.Token);
                if (Closed || epoch != Epoch) return;
                if (writes.RetryScoutWithdrawal() != ScoutChoiceSave.Saved) continue;
                if (read().ConsentState == "declined") await SyncAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (Closed) { }
    }

    internal async Task<string?> AdviceAsync(string? repo)
    {
        if (Closed) return null;
        var choice = read();
        var owner = identity.LoginIdentity;
        int epoch = Epoch;
        bool accepted = choice.ConsentState == "accepted";
        string? gpu = accepted ? (await Task.Run(writes.Hardware, lifetime.Token)).Gpu : null;
        if (Closed || epoch != Epoch || !ReferenceEquals(owner, identity.LoginIdentity) ||
            !ReferenceEquals(choice, read()) || accepted != (choice.ConsentState == "accepted")) return null;
        return LauncherTelemetryClient.BuildScoutAdviceUrl(accepted, repo, gpu);
    }

    internal async Task SyncAsync()
    {
        // Serialize login, startup and toggle requests. Re-read the latest desired state
        // after waiting. An obsolete grant response must never overwrite a newer refusal.
        if (Closed) return;
        int epoch = Epoch;
        long uid = accountId();
        var owner = identity.LoginIdentity;
        await _scoutSync.WaitAsync(lifetime.Token).ConfigureAwait(true);
        try
        {
            if (Closed || epoch != Epoch || uid != accountId() || !ReferenceEquals(owner, identity.LoginIdentity)) return;
            var login = identity.Active;
            if (uid != 0 && login?.Uid != uid) return;
            if (!_scoutReceipt.Retry(read(), uid))
            {
                failed();
                return;
            }
            var telemetry = read();
            bool accepted = telemetry.ConsentState == "accepted";
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            if (accepted) _activeScoutGrant = request;
            bool StillCurrent() => !Closed && !request.IsCancellationRequested && epoch == Epoch
                && accepted == (telemetry.ConsentState == "accepted")
                && ReferenceEquals(owner, identity.LoginIdentity) && ReferenceEquals(login?.Login, identity.Active?.Login)
                && uid == accountId() && ReferenceEquals(telemetry, read());
            string? token = login == null ? null : identity.TokenFor(login);
            var action = ScoutConsentPlan.Resolve(accepted, telemetry.StarScoutChoicePending,
                telemetry.StarScoutSynced, telemetry.StarScoutSyncUid, uid);
            if (action != ScoutAccountAction.None && !string.IsNullOrWhiteSpace(token))
            {
                if (action == ScoutAccountAction.Grant && telemetry.StarScoutSyncUid == 0)
                {
                    if (!writes.EditScoutSync(telemetry, t => t.StarScoutSyncUid = uid))
                    {
                        failed();
                        return;
                    }
                    telemetry = read();
                }
                // Existing installations only reconcile existing grants. Only a new explicit
                // choice may grant access, so an older device cannot restore a revoked badge.
                if (!StillCurrent()) return;
                bool synced = await writes.UpdateConsent(
                    accepted, token, action == ScoutAccountAction.Reconcile, request.Token).ConfigureAwait(true);
                if (!StillCurrent()) return;
                if (synced)
                {
                    if (!_scoutReceipt.Record(telemetry, uid, t =>
                    {
                        t.StarScoutSynced = accepted;
                        t.StarScoutChoicePending = false;
                        t.StarScoutSyncUid = uid;
                    }))
                    {
                        failed();
                        return;
                    }
                    telemetry = read();
                    if (StillCurrent() && uid != 0) lifetime.TryRun("scout.refresh", refresh);
                }
            }

            if (!accepted || telemetry.StarScoutHardwareV2Sent || !StillCurrent() || telemetry.ConsentState != "accepted") return;
            var spec = (await Task.Run(writes.Hardware, request.Token)) with { ConsentVersion = telemetry.ConsentVersion };
            if (!StillCurrent()) return;
            bool sent = await writes.ReportHardware(spec, request.Token).ConfigureAwait(true);
            if (sent && StillCurrent())
            {
                if (!_scoutReceipt.Record(telemetry, uid, t => t.StarScoutHardwareV2Sent = true))
                    failed();
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("telemetry", $"consent sync skipped: {error.GetType().Name}");
        }
        finally
        {
            _activeScoutGrant = null;
            _scoutSync.Release();
        }
    }
}
