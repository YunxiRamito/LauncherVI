using LauncherVI.Engine;

namespace LauncherVI;

// Recovery plans contain only graphics settings. Apply and pin saves on the live owner.
internal sealed class LaunchSaveSession(LauncherSettings live, string repo, Func<bool> current)
{
    private int _claimed;
    private Func<bool>? _unchanged;
    internal bool Current() => current() && (_unchanged?.Invoke() ?? true);

    internal async Task<bool> ApplyAsync(Func<LauncherSettings, Task<bool>> apply)
    {
        if (Interlocked.Exchange(ref _claimed, 1) != 0 || !Current()) return false;
        bool applied = false;
        try { applied = await apply(live) && current(); }
        finally { if (!applied) _unchanged = static () => false; }
        if (!applied) return false;
        _unchanged = LaunchSavePreparation.TrackSelection(live, repo);
        return true;
    }
}

internal readonly record struct LaunchSavePreparation(bool ProfileUnavailable, SaveOperationResult? Failure)
{
    internal bool CanSkip => Failure?.FailureOperation is "SaveConflict" or "SaveSourceMissing" or "SaveInvalid";

    // Preview gets an isolated plan. At launch, mutate only the plan passed to the game.
    internal static string? Route(int profile, Dictionary<string, string> environment, string executable)
    {
        if (profile == 0) return LauncherSaves.ResolveRuntimeSavesDir(environment, LauncherPaths.DataDir);
        string home = LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, profile);
        if (!LauncherSaves.RouteProfile(environment, home, LauncherVersionContract.PortEnvPrefix(executable)))
            return null;
        string runtime = LauncherSaves.ResolveRuntimeSavesDir(environment, LauncherPaths.DataDir);
        return StringComparer.OrdinalIgnoreCase.Equals(runtime, LauncherSaves.ProfileSaves(home)) ? runtime : null;
    }

    internal static Func<bool> TrackSelection(LauncherSettings settings, string repo)
    {
        var expected = LauncherSaves.PendingSelectionFor(settings, repo);
        return () => LauncherSaves.PendingSelectionFor(settings, repo) == expected;
    }

    internal static async Task<bool> PrepareAsync(LauncherSettings settings, string repo,
        Dictionary<string, string> environment, string executable, Func<bool> persist, Func<bool> current,
        Action<string> log, Action<string> warn, Action<string?> report,
        Func<SaveOperationResult?, string> describe, Func<string, Func<bool>, Task<bool>> ask,
        Func<string, Task> fail, Func<Task> resume, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!current()) throw new OperationCanceledException(token);
        var save = await ApplyAsync(settings, repo, environment, executable, persist, log, current, token);
        var unchanged = TrackSelection(settings, repo);
        bool Active() => !token.IsCancellationRequested && current() && unchanged();
        return await save.ContinueAsync(settings, repo, persist, current, PresentAsync, resume, warn, token);

        async Task<bool> PresentAsync(SaveOperationResult? failure, bool canSkip)
        {
            if (failure != null)
            {
                try { report(failure.FailureOperation); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    warn($"存档失败上报异常：{error.GetType().Name}");
                }
            }
            if (!Active()) throw new OperationCanceledException(token);
            string detail = describe(failure);
            if (!Active()) throw new OperationCanceledException(token);
            if (canSkip) return await ask(detail, Active);
            await fail(detail);
            return false;
        }
    }

    internal async Task<bool> ContinueAsync(LauncherSettings settings, string repo, Func<bool> persist,
        Func<bool> current, Func<SaveOperationResult?, bool, Task<bool>> present, Func<Task> resume,
        Action<string> warn, CancellationToken token)
    {
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!current()) throw new OperationCanceledException(token);
        }

        Check();
        if (!ProfileUnavailable && Failure is null) return true;
        bool canSkip = !ProfileUnavailable && CanSkip;
        var pending = LauncherSaves.PendingSelectionFor(settings, repo);
        if (Failure is { } error && !string.IsNullOrEmpty(error.DiagnosticReason))
            warn($"存档同步被拦截（{error.FailureOperation ?? "unknown"} / {error.DiagnosticReason}）");
        if (!await present(Failure, canSkip) || !canSkip) return false;
        Check();
        bool cleared = LauncherSaves.SkipPendingSlot(settings, repo, pending, persist, token);
        var unchanged = TrackSelection(settings, repo);
        warn(cleared
            ? "用户已跳过冲突的待同步存档并直接启动游戏（未覆盖任何存档文件）"
            : "用户选择跳过本次待同步存档直接启动（设置保存未完成，已按当前存档继续）");
        Check();
        if (!unchanged()) throw new OperationCanceledException(token);
        await resume();
        Check();
        if (!unchanged()) throw new OperationCanceledException(token);
        return true;
    }

    internal static async Task<LaunchSavePreparation> ApplyAsync(LauncherSettings settings, string repo,
        Dictionary<string, string> environment, string executable, Func<bool> persist,
        Action<string> log, Func<bool> current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // CNF has a fixed player and its own manifest format. Preserve any
        // pending choice for the original port, including its profile.
        if (LauncherSaves.IsCnf(repo)) return default;
        string slot = LauncherSaves.ActiveSlotFor(settings, repo);
        int profile = settings.Saves.Profile;
        string? directory = Route(profile, environment, executable);
        if (directory is null) return new(true, null);

        token.ThrowIfCancellationRequested();
        // Choosing a slot is not consent to replace progress in another runtime directory.
        var pending = await LauncherSaves.ApplyPendingSlotAsync(settings, repo, directory, persist, current, token, createOnly: true);
        if (pending is { Ok: false }) return new(false, pending);
        if (pending is not null)
            log($"已从选中的来源同步存档：{slot} → {directory}");
        else if (profile == 0)
        {
            token.ThrowIfCancellationRequested();
            if (LauncherSaves.TryMigrateLegacySlot(settings, repo, directory, null))
                log($"已同步存档：{slot} → {directory}");
        }
        return default;
    }
}
