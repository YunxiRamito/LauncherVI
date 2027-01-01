namespace LauncherVI;

// The launch module only consumes the result and the lifetime of this run's
// notices. Save owns the selected slot, the account and the retry operation.
internal enum GameBackupState { Invalidated, Complete, Failed, Unavailable }
internal enum GameBackupChoice { Return, Retry, Exit }
internal readonly record struct GameBackupOutcome(GameBackupState State, Task Closed);
internal sealed record GameExitActions(Func<bool> AutoQuit, Action Exit, Task ScoutClosed,
    Func<bool, Task<GameBackupOutcome>>? Backup, Func<bool> BackupCurrent,
    Func<bool, Func<bool>, Task<GameBackupChoice>> Ask);

internal sealed class GameExitCompletion(GameSettingsSession.DeferredExit deferred,
    ModuleLifetime lifetime, GameExitActions actions, Func<bool> current, Action restore,
    TimeSpan? noticeLimit = null) : IDisposable
{
    private readonly int _restoreEpoch = deferred.RestoreEpoch;
    private GameSettingsSession.Run? _run;
    private bool _autoQuit;
    private bool _started;

    // Capture the last live owner before Finish removes its process. A stale
    // observer must never close a new game, even if both ran the same port.
    internal void Reserve(GameSettingsSession.Run run)
    {
        if (!deferred.BeginFinishing(run)) return;
        _run = run;
        // Enabling the setting from a restored window applies to the next
        // game. It cannot turn an ongoing background save into a quit.
        lifetime.TryRun("game.exit-setting", () => _autoQuit = actions.AutoQuit());
    }

    internal bool WantsExit() => _run != null && current() && (deferred.Pending ||
        (_autoQuit && _restoreEpoch == deferred.RestoreEpoch && actions.AutoQuit()));

    internal async Task CompleteAsync(Task reporting)
    {
        if (_started || _run == null || !current()) return;
        _started = true;
        bool retry = false;
        try
        {
            while (current())
            {
                var outcome = actions.Backup is { } upload
                    ? await upload(retry)
                    : new GameBackupOutcome(GameBackupState.Complete, Task.CompletedTask);
                if (!WantsExit()) return;
                if (outcome.State == GameBackupState.Invalidated) break;

                // The upload has its own cancellation policy. A stalled report or
                // an undismissed window returns control to the user, never a quit.
                await Task.WhenAll(reporting, actions.ScoutClosed, outcome.Closed)
                    .WaitAsync(noticeLimit ?? TimeSpan.FromSeconds(45), lifetime.Token);
                if (!WantsExit()) return;
                if (!actions.BackupCurrent()) break;
                if (outcome.State != GameBackupState.Complete)
                {
                    bool CanAsk() => WantsExit() && actions.BackupCurrent();
                    if (!CanAsk()) break;
                    bool canRetry = outcome.State == GameBackupState.Failed;
                    var choice = await actions.Ask(canRetry, CanAsk);
                    if (!CanAsk() || choice == GameBackupChoice.Return) break;
                    if (canRetry && choice == GameBackupChoice.Retry)
                    {
                        retry = true;
                        continue;
                    }
                    if (choice != GameBackupChoice.Exit) break;
                }

                if (WantsExit() && Release() && current()) actions.Exit();
                return;
            }
        }
        catch (OperationCanceledException) when (lifetime.Token.IsCancellationRequested) { return; }
        catch (Exception error) { lifetime.Report("game.finish", error); }
        if (current()) lifetime.TryRun("game.restore", restore);
    }

    private bool Release()
    {
        var run = _run;
        _run = null;
        return run != null && deferred.EndFinishing(run);
    }

    public void Dispose() => Release();
}
