using LauncherVI.Engine;
using System.Security.Cryptography;

namespace LauncherVI;

internal delegate Task<(CloudBackupSession? Backup, bool Stop)> PrepareCloudSave(
    string repo, LaunchPlan plan, IDisposable operation, Func<bool> launchCurrent, CancellationToken token);

internal enum CloudBackupResult { Skipped, Succeeded, Failed, Invalidated, Unavailable }

internal sealed record CloudBackupSession(CloudSaveRun.Binding? Destination, LauncherCloudSaveClient Client, int Revision)
{
    internal CloudBackupSession(CloudSaveRun run, LauncherCloudSaveClient client, int revision)
        : this(run.Destination, client, revision) => Run = run;

    internal static CloudBackupSession Invalidated(LauncherCloudSaveClient client, int revision) =>
        new(Destination: null, client, revision) { Result = CloudBackupResult.Invalidated };

    internal CloudSaveRun? Run { get; }
    internal CloudSaveRun.Change? Target { get; set; }
    internal string? UnconfirmedSha256 { get; set; }
    internal CloudBackupResult? Result { get; set; }
    internal CancellationToken ExitToken { get; set; }
}

internal sealed class CloudSaveSession(WindowSettings settings, SaveAccess access, ModuleLifetime lifetime,
    Func<LauncherCloudSaveClient?> capture, Func<CancellationToken, Task<long?>> signIn,
    Func<CancellationToken, Task> ask, Func<CloudSaveConflict, Func<bool>, CancellationToken, Task<bool>> confirm,
    Action<string, string> notice, Action refresh)
{
    private int _revision;
    private bool _signingIn;
    private CancellationTokenSource? _exitBackup;

    internal bool SigningIn => _signingIn;
    internal bool ShouldAsk => CloudSaveConsent.ShouldAsk(settings.Current.Saves.CloudBackupOwner);
    internal bool Enabled() => capture() is { } client &&
        CloudSaveConsent.IsEnabled(settings.Current.Saves.CloudBackupOwner, client.Uid);

    private void InvalidateBackup()
    {
        Interlocked.Increment(ref _revision);
        var work = _exitBackup;
        _exitBackup = null;
        if (work != null)
            _ = lifetime.ObserveAsync("saves.cancel-backup", work.CancelAsync());
    }

    internal async Task SetAsync(bool enabled, CancellationToken token)
    {
        if (lifetime.Token.IsCancellationRequested || token.IsCancellationRequested || _signingIn) return;
        long? previous = settings.Current.Saves.CloudBackupOwner;
        long owner = 0;
        if (enabled)
        {
            var client = capture();
            if (client is null)
            {
                _signingIn = true;
                long? uid;
                try { uid = await signIn(token); }
                finally { _signingIn = false; }
                if (lifetime.Token.IsCancellationRequested || token.IsCancellationRequested ||
                    (client = capture()) is null || uid != client.Uid) return;
            }
            owner = client.Uid;
        }
        if (CloudSaveConsent.Commit(settings, previous, owner))
            InvalidateBackup();
        else notice("saves.preference", "savesCloudChoiceFailed");
        refresh();
    }

    internal async Task<(CloudBackupSession? Backup, bool Stop)> PrepareAsync(
        string repo, LaunchPlan plan, IDisposable operation, Func<bool> launchCurrent, CancellationToken token)
    {
        CloudBackupSession? backup = null;
        bool stop = false;
        await lifetime.RunAsync("saves.prepare", async () =>
        {
            if (token.IsCancellationRequested || !launchCurrent()) return;
            // A later launch owns the next exit even when it keeps the same login and folder.
            InvalidateBackup();
            // CNF uses its own native saves. Leave first-use consent for a supported launch.
            if (LauncherSaves.IsCnf(repo)) return;
            if (ShouldAsk) await ask(token);
            if (token.IsCancellationRequested || !launchCurrent() || !Enabled() ||
                capture() is not { } client) return;
            int revision = _revision;
            bool Current() => !token.IsCancellationRequested && !lifetime.Token.IsCancellationRequested &&
                revision == Volatile.Read(ref _revision) && client.IsCurrent;
            async Task<bool> Confirm(CloudSaveConflict conflict)
            {
                bool CanShow() => launchCurrent() && Current() && client.Online && Enabled();
                // Module isolation can absorb unexpected exceptions. Once confirmed,
                // require an explicit successful return before launching the game.
                stop = await confirm(conflict, CanShow, token);
                return stop;
            }
            // An interrupted comparison still permits play. The module boundary
            // may absorb a read failure, so do not authorize quit until it returns.
            backup = CloudBackupSession.Invalidated(client, revision);
            var result = await CloudSaveLaunch.PrepareAsync(access,
                operation, repo, plan, client, Current, Confirm, token, launchCurrent);
            stop = result.Stop;
            if (stop || !launchCurrent() || !Current()) return;
            if (result.Run is { } run) backup = new(run, client, revision);
            else if (result.Unavailable is { } destination) backup = new(destination, client, revision);
            else backup = null; // This launch does not use the configured save root.
            if (result.Notice is { } key)
                notice("saves.compare", key);
        });
        return (backup, stop);
    }

    private bool Current(CloudBackupSession backup, LauncherSettings owner) =>
        !lifetime.Token.IsCancellationRequested && !backup.ExitToken.IsCancellationRequested &&
        backup.Revision == Volatile.Read(ref _revision) && backup.Client.IsCurrent &&
        CloudSaveConsent.IsEnabled(owner.Saves.CloudBackupOwner, backup.Client.Uid) && backup.Destination?.Matches(owner) == true;

    internal bool CanRetry(CloudBackupSession backup) =>
        backup.Result == CloudBackupResult.Failed && CanFinish(backup);

    internal bool CanFinish(CloudBackupSession backup)
    {
        if (_exitBackup != null || backup.Result is null or CloudBackupResult.Invalidated) return false;
        try
        {
            if (Current(backup, settings.Current)) return true;
            backup.Result = CloudBackupResult.Invalidated;
        }
        catch (Exception error) { lifetime.Report("saves.backup-settings", error); }
        return false;
    }

    internal async Task<CloudBackupResult> BackupAsync(CloudBackupSession backup,
        Func<(Action<long, long> Report, Action<bool?> Finish)> show, CancellationToken token = default)
    {
        // A late retry must never cancel, replace or finish another launch's transfer.
        if (_exitBackup != null || backup.Result is not (null or CloudBackupResult.Failed))
            return CloudBackupResult.Invalidated;
        if (backup.Result is null) backup.ExitToken = token;
        if (backup.Run is not { } run)
        {
            // Even if files have since become readable, there is no trustworthy before/after comparison.
            backup.Result = CloudBackupResult.Unavailable;
            return CanFinish(backup) ? CloudBackupResult.Unavailable : CloudBackupResult.Invalidated;
        }
        using var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token, backup.ExitToken);
        _exitBackup = work;
        var stop = work.Token;
        bool Owned() => !stop.IsCancellationRequested && ReferenceEquals(_exitBackup, work) && backup.Revision == _revision;
        bool Valid() => Owned() && Current(backup, settings.Current);
        Action<bool?>? finish = null;
        string stage = "saves.backup-settings";
        string? pendingHash = backup.UnconfirmedSha256;
        bool uploaded = false;
        var result = CloudBackupResult.Invalidated;
        try
        {
            if (Owned()) result = await TransferAsync();
        }
        catch (WorkshopSaveChangedException) { /* The original player or folder is no longer available. */ }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            lifetime.Report(stage, error);
            // A verified receipt must never be replayed if the local post-check failed.
            result = uploaded ? CloudBackupResult.Invalidated : CloudBackupResult.Failed;
        }
        finally
        {
            result = Recheck(result);
            if (finish != null)
            {
                lifetime.Cleanup("saves.backup-finish", () => finish(result == CloudBackupResult.Invalidated
                    ? null : result == CloudBackupResult.Succeeded));
                result = Recheck(result);
            }
            backup.UnconfirmedSha256 = result == CloudBackupResult.Failed ? pendingHash : null;
            backup.Result = result;
            if (ReferenceEquals(_exitBackup, work)) _exitBackup = null;
        }
        return result;

        CloudBackupResult Recheck(CloudBackupResult outcome)
        {
            if (outcome == CloudBackupResult.Invalidated) return outcome;
            try { return Valid() ? outcome : CloudBackupResult.Invalidated; }
            catch (Exception error)
            {
                lifetime.Report("saves.backup-settings", error);
                return uploaded ? CloudBackupResult.Invalidated : CloudBackupResult.Failed;
            }
        }

        async Task<CloudBackupResult> TransferAsync()
        {
            var owner = await WaitAsync(Task.Run(access.ReadSettings, stop));
            if (!Owned() || !Current(backup, owner)) return CloudBackupResult.Invalidated;
            stage = "saves.backup-scan";
            var change = await WaitAsync(Task.Run(() => run.LatestChange(owner, stop), stop));
            if (!Valid() || backup.Target?.Matches(change) == false) return CloudBackupResult.Invalidated;
            if (change is null) return CloudBackupResult.Skipped;
            backup.Target = change;
            stage = "saves.backup-progress";
            var progress = show();
            finish = progress.Finish;
            if (!Valid()) return CloudBackupResult.Invalidated;
            // A timed-out POST may already have consumed a cloud slot. Only an explicit
            // retry of this exact change may consult the original login's receipt list.
            if (backup.Result == CloudBackupResult.Failed && pendingHash is { } previous)
            {
                stage = "saves.backup-reconcile";
                if (!backup.Client.Online) return CloudBackupResult.Failed;
                var items = await WaitAsync(backup.Client.ListAsync(stop));
                if (!Valid()) return CloudBackupResult.Invalidated;
                if (!backup.Client.Online) return CloudBackupResult.Failed;
                if (items.Any(item => item.SlotId == change.Slot.Id &&
                    string.Equals(item.Sha256, previous, StringComparison.OrdinalIgnoreCase)))
                    return await VerifyAsync(change);
                pendingHash = null;
            }
            stage = "saves.backup-pack";
            var zip = await WaitAsync(Task.Run(() => change.Pack(access, owner, run.Scope, stop), stop));
            if (!Valid()) return CloudBackupResult.Invalidated;
            stage = "saves.backup-upload";
            await WaitAsync(Task.Run(() =>
            {
                var digest = Convert.ToHexString(SHA256.HashData(zip));
                if (!Current(backup, access.ReadSettings())) throw new WorkshopSaveChangedException();
                return backup.Client.UploadAsync(change.Slot.Id, zip, stop, (sent, total) =>
                {
                    if (stop.IsCancellationRequested) return;
                    // The client reports zero bytes immediately before submitting the request.
                    progress.Report(sent, total);
                    pendingHash = digest;
                });
            }, stop));
            return await VerifyAsync(change);
        }

        async Task<CloudBackupResult> VerifyAsync(CloudSaveRun.Change change)
        {
            uploaded = true;
            if (!Valid()) return CloudBackupResult.Invalidated;
            stage = "saves.backup-verify";
            var latest = await WaitAsync(Task.Run(() => run.LatestChange(access.ReadSettings(), stop), stop));
            return change.Matches(latest) ? CloudBackupResult.Succeeded : CloudBackupResult.Invalidated;
        }

        async Task<T> WaitAsync<T>(Task<T> pending)
        {
            try { return await pending.WaitAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                _ = lifetime.ObserveAsync(stage, pending);
                throw;
            }
        }
    }
}
