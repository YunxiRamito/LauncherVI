namespace LauncherVI.Engine;

/// <summary>
/// Only one launch or port mutation may own the shared installation at a time.
/// Never queue a stale UI request or transfer ownership on cancellation or timeout.
/// </summary>
internal sealed class LauncherPortOperation
{
    private Lease? _current;

    internal bool IsBusy => Volatile.Read(ref _current) != null;

    internal IDisposable? TryEnter()
    {
        var lease = new Lease(this);
        return Interlocked.CompareExchange(ref _current, lease, null) is null ? lease : null;
    }

    private sealed class Lease(LauncherPortOperation owner) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner._current, null, this);
    }
}
