using LauncherVI.Engine;

namespace LauncherVI;

// One active preparation per window. The running game has its own lifetime.
internal sealed class LaunchPreparation
{
    private CancellationTokenSource? _source;
    private bool _reported;
    private int _generation;
    internal int Generation => Volatile.Read(ref _generation);
    internal bool ForceStopped { get; private set; }

    internal int NewAttempt()
    {
        if (Active) throw new InvalidOperationException("Launch preparation already active");
        ForceStopped = false;
        return Interlocked.Increment(ref _generation);
    }

    internal void MarkForceStopped() => ForceStopped = true;

    internal LauncherJob? Job { get; private set; }
    internal DateTime? StartedAt { get; private set; }
    internal bool Active => _source != null;

    internal CancellationToken Begin(CancellationToken lifetime, LauncherJob? job = null)
    {
        if (Active) throw new InvalidOperationException("Launch preparation already active");
        _source = CancellationTokenSource.CreateLinkedTokenSource(lifetime, job?.Token ?? default);
        Job = job;
        StartedAt = job?.StartedAt ?? DateTime.UtcNow;
        _reported = false;
        return _source.Token;
    }

    internal bool Owns(int generation, LauncherJob job) =>
        Generation == generation && !ForceStopped && ReferenceEquals(Job, job) &&
        _source?.IsCancellationRequested == false && job.State != LauncherJobState.Cancelled;

    internal bool CanProcessExtras(int generation, LauncherJob job, bool portUpdate) =>
        Generation == generation && job.IsRunning && (portUpdate || Owns(generation, job));

    internal bool TryReportFailure(LauncherJob job) => TryReportFailure(job, out _);

    internal bool TryReportFailure(LauncherJob job, out double seconds)
    {
        seconds = 0;
        if (ForceStopped || !ReferenceEquals(Job, job) || _reported || _source?.IsCancellationRequested != false ||
            job.State == LauncherJobState.Cancelled) return false;
        seconds = Math.Max(0, (DateTime.UtcNow - job.StartedAt).TotalSeconds);
        _reported = true;
        return true;
    }

    internal void Cancel()
    {
        var job = Job;
        if (_source is { } source) _ = LauncherJob.SignalCancellationAsync(source);
        job?.Cancel();
    }

    internal async Task<bool> RestoreAsync(int generation, ModuleLifetime launch, ModuleLifetime repository,
        ModuleLifetime update, Action resumeContent, Action resumeUpdate, Func<bool> visible,
        Action stopStage, Func<Task> restore, Action availability, Action stopButton, Action? destination)
    {
        bool Current() => Generation == generation && !launch.Token.IsCancellationRequested && visible();
        if (!Current()) return false;
        repository.TryRun("launch.resume-content", resumeContent);
        if (!Current()) return false;
        update.TryRun("launch.resume-update", resumeUpdate);
        if (!Current()) return false;
        launch.TryRun("launch.stop-stage", stopStage);
        if (!Current()) return false;
        await launch.RunAsync("launch.restore", restore);
        if (!Current()) return false;
        launch.TryRun("launch.availability", availability);
        if (!Current()) return false;
        launch.TryRun("launch.stop-button", stopButton);
        if (destination == null || !Current()) return false;
        launch.TryRun("launch.destination", destination);
        return Current();
    }

    internal void Finish(Action watch)
    {
        try { watch(); }
        finally { End(); }
    }

    internal void End()
    {
        _source?.Dispose();
        _source = null;
        Job = null;
        StartedAt = null;
    }
}

internal enum LaunchPage { None, Settings, Ai, SaveFailed }

internal sealed class LaunchNavigation(LaunchStep step, string repo, LaunchSelection saved)
{
    internal LaunchPage Resolve(Func<bool> current, Func<LaunchSelection> read, Func<string, bool> select,
        Func<bool> signedIn)
    {
        if (step is not (LaunchStep.OpenFullSettings or LaunchStep.AskAi) || !current() || read() != saved)
            return LaunchPage.None;
        if (step == LaunchStep.AskAi) return signedIn() && current() && read() == saved ? LaunchPage.Ai : LaunchPage.None;
        if (string.Equals(saved.Repo, repo, StringComparison.OrdinalIgnoreCase)) return LaunchPage.Settings;
        if (!select(repo)) return current() && read() == saved ? LaunchPage.SaveFailed : LaunchPage.None;
        return current() && read() == (saved with { Repo = repo }) ? LaunchPage.Settings : LaunchPage.None;
    }
}
