namespace LauncherVI;

// UI-thread coordinator. A change in release identity invalidates delayed work.
internal sealed class StartupUpdateCheck
{
    internal readonly record struct State(object? Release, bool Closing, bool Manual, bool Prepared,
        bool GameActive, bool Preparing);
    internal enum Next { None, Prepare, Download }
    internal bool ResumePending { get; private set; }
    internal void Defer() => ResumePending = true;
    private bool _resumeQueued;

    internal void GameChanged(Func<bool> playing, Func<bool> closing, UpdateOperation download,
        bool preparing, Action cancelPreparation, Func<Action, bool> enqueue, Action resume)
    {
        if (closing()) return;
        if (playing())
        {
            if (!download.Automatic && !preparing) return;
            Defer();
            try { download.CancelAutomatic(); }
            finally { if (preparing) cancelPreparation(); }
            return;
        }
        if (!ResumePending || _resumeQueued) return;
        _resumeQueued = true;
        bool accepted = false;
        try
        {
            accepted = enqueue(() =>
            {
                _resumeQueued = false;
                if (ResumePending && !closing() && !playing()) resume();
            });
        }
        finally
        {
            if (!accepted) _resumeQueued = false;
        }
    }

    internal enum ModeChange { Rejected, Resumed, Stopped }

    internal ModeChange ChangeMode(bool manual, bool silent, Func<bool> persist, Func<bool> playing,
        UpdateOperation check, UpdateOperation download, Action stopNotes, Action invalidate, Action resume)
    {
        if (!persist()) return ModeChange.Rejected;
        if (silent)
        {
            resume();
            return ModeChange.Resumed;
        }

        ResumePending = !manual && Waiting && playing();
        download.Stop();
        try
        {
            if (manual)
            {
                check.CancelAutomatic();
                stopNotes();
            }
        }
        finally
        {
            try { invalidate(); }
            finally { Wake(); }
        }
        return ModeChange.Stopped;
    }

    internal static bool Eligible(bool silent, bool required, bool rollback, string? skipped, string version) =>
        silent && !required && !rollback && !string.Equals(skipped, version, StringComparison.OrdinalIgnoreCase);

    internal Next Resume(bool playing, bool busy, bool eligible, bool preparing, bool verified, bool prepared, bool offline)
    {
        if (Waiting && !playing)
        {
            ResumePending = false;
            Wake();
        }
        if (busy || Restoring || !eligible) return Next.None;
        if (playing)
        {
            Defer();
            return Next.None;
        }
        if (preparing) return Next.None;
        ResumePending = false;
        if (verified) return prepared ? Next.None : Next.Prepare;
        return offline ? Next.None : Next.Download;
    }

    private bool _pending;
    private TaskCompletionSource? _idle;
    internal bool Restoring { get; private set; }
    internal bool Waiting => _idle is not null;
    internal void Wake() => _idle?.TrySetResult();

    internal bool DeferDuringRestore(bool interactive)
    {
        if (!Restoring) return false;
        _pending |= interactive;
        return true;
    }

    internal async Task RunAsync(TimeSpan delay, CancellationToken token, Func<Task<bool>> restore,
        Func<State> read, Func<bool, Task> check, Action resume, Action deferResume)
    {
        token.ThrowIfCancellationRequested();
        Restoring = true;
        bool restored;
        try { restored = await restore(); }
        finally { Restoring = false; }
        if (token.IsCancellationRequested || read().Closing) return;
        var initial = read();
        if (_pending)
        {
            _pending = false;
            await check(true);
            // A failed manual check must not disarm a restored silent package.
            if (restored && !token.IsCancellationRequested && !read().Closing &&
                ReferenceEquals(initial.Release, read().Release)) resume();
            return;
        }
        if (initial.Manual) return;
        if (restored) resume();
        await Task.Delay(delay, token);
        while (!token.IsCancellationRequested)
        {
            var state = read();
            if (state.Closing || state.Manual || state.Prepared ||
                !ReferenceEquals(initial.Release, state.Release)) return;
            if (!state.GameActive && !state.Preparing)
            {
                await check(false);
                return;
            }
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                if (state.GameActive) deferResume();
                await _idle.Task.WaitAsync(token);
            }
            finally { _idle = null; }
        }
    }
}
