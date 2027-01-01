namespace LauncherVI;

internal readonly record struct LaunchSelection(string? Repo, string Version);

// The picker may have an implicit version while the settings retain an explicit one.
internal sealed class LaunchSelectionGuard(Func<LaunchSelection> picker, (string Repo, string Version) saved)
{
    private LaunchSelection _expected = picker();
    internal (string Repo, string Version) Saved => saved;
    internal bool Current() => picker() == _expected;
    internal void Adopt(string version) => _expected = _expected with { Version = version };
}

internal enum LaunchAdmissionResult { Blocked, Clearing, Ready }

// UI-thread owner. The shared notice refresh may outlive a launch click.
internal sealed class LaunchAdmission
{
    internal bool Waiting { get; private set; }

    internal async Task<LaunchAdmissionResult> CheckAsync(Func<LaunchSelection> read,
        Func<bool> blocked, Func<bool> clearing, Func<Task> refresh, CancellationToken token,
        int timeoutMs = 3000)
    {
        if (Waiting || token.IsCancellationRequested || blocked()) return LaunchAdmissionResult.Blocked;
        if (clearing()) return LaunchAdmissionResult.Clearing;
        var selection = read();
        if (string.IsNullOrEmpty(selection.Repo)) return LaunchAdmissionResult.Ready;
        Waiting = true;
        try
        {
            await refresh().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token);
        }
        catch (TimeoutException) { /* The shared task still owns its result. */ }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return LaunchAdmissionResult.Blocked; }
        finally { Waiting = false; }
        return token.IsCancellationRequested || blocked() || clearing() || selection != read()
            ? LaunchAdmissionResult.Blocked : LaunchAdmissionResult.Ready;
    }
}
