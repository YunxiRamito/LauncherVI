namespace LauncherVI;

// UI-thread ownership shared by feed checks, required updates and install dialogs.
// TryBegin borrows the caller's source. RunAsync owns a single linked attempt.
internal sealed class UpdateOperation
{
    private CancellationTokenSource? _owner;
    internal bool Busy => _owner is not null;
    internal bool Automatic { get; private set; }

    internal bool TryBegin(CancellationTokenSource action, bool automatic = false)
    {
        if (Busy) return false;
        _owner = action;
        Automatic = automatic;
        return true;
    }

    internal bool Owns(CancellationTokenSource action) => ReferenceEquals(_owner, action);

    internal bool IsActive(CancellationToken token) =>
        !token.IsCancellationRequested && _owner is { } action && action.Token == token;

    // A cancel button keeps the dialog open until the transfer unwinds. Dismissing
    // the dialog revokes ownership immediately, so late callbacks cannot reset it.
    internal async Task RunAsync(CancellationToken parent, Func<CancellationToken, Task> work, Action reset)
    {
        if (Busy || parent.IsCancellationRequested) return;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(parent);
        if (!TryBegin(attempt)) return;
        try { await work(attempt.Token); }
        finally
        {
            if (End(attempt) && !parent.IsCancellationRequested) reset();
        }
    }

    internal bool End(CancellationTokenSource action)
    {
        if (!Owns(action)) return false;
        _owner = null;
        Automatic = false;
        return true;
    }

    internal void CancelAutomatic()
    {
        if (Automatic) Cancel();
    }

    internal void Cancel()
    {
        if (_owner is { } action) _ = CancelAsync(action);
    }

    internal void Stop()
    {
        if (_owner is not { } action) return;
        End(action);
        _ = CancelAsync(action);
    }

    internal static async Task CancelAsync(CancellationTokenSource action)
    {
        try { await action.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* A faulty subscriber cannot block the next operation. */ }
    }
}

// One open dialog owns a specific release, even if another feed publishes the same tag.
internal sealed class UpdateDialogSession<T>(T? release, Func<T?> available, Func<bool> active) where T : class
{
    internal bool Current() => active() && (release is null || ReferenceEquals(release, available()));
    internal T? Target => Current() ? release : null;

    internal bool Ignore(Func<bool> save, Action cancel, Action clear)
    {
        if (Target is null) return true;
        if (!save()) return false;
        if (Current()) cancel();
        if (Current()) clear();
        return true;
    }
}
