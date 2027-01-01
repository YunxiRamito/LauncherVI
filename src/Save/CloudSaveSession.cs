using LauncherVI.Engine;

namespace LauncherVI;

internal delegate Task<(CloudBackupSession? Backup, bool Stop)> PrepareCloudSave(
    string repo, LaunchPlan plan, IDisposable operation, Func<bool> launchCurrent, CancellationToken token);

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

    private void CancelBackup()
    {
        if (_exitBackup is { } work)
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
        {
            _revision++;
            CancelBackup();
        }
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
            if (!launchCurrent()) return;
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
            var result = await CloudSaveLaunch.PrepareAsync(access,
                operation, repo, plan, client, Current, Confirm, token, launchCurrent);
            stop = result.Stop;
            if (stop || !launchCurrent() || !Current()) return;
            if (result.Run is { } run) backup = new(run, client, revision);
            if (result.Notice is { } key)
                notice("saves.compare", key);
        });
        return (backup, stop);
    }

    internal async Task BackupAsync(CloudBackupSession backup, Func<(Action<long, long> Report, Action<bool?> Finish)> show)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        CancelBackup();
        _exitBackup = work;
        try
        {
            await backup.UploadLatestAsync(access,
                () => !lifetime.Token.IsCancellationRequested && backup.Revision == _revision && Enabled(),
                show, work.Token);
        }
        finally { if (ReferenceEquals(_exitBackup, work)) _exitBackup = null; }
    }
}
