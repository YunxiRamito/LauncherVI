namespace LauncherVI.Engine;

/// <summary>
/// Launches and other port mutations are exclusive. Update batches can share the
/// installation with other update batches, using per-repository locks for writes.
/// Never queue a stale UI request or transfer ownership on cancellation or timeout.
/// </summary>
internal sealed class LauncherPortOperation
{
    private readonly object _gate = new();
    private bool _exclusive;
    private int _updates;

    internal bool IsBusy
    {
        get { lock (_gate) return _exclusive || _updates != 0; }
    }

    internal IDisposable? TryEnter()
    {
        lock (_gate)
        {
            if (_exclusive || _updates != 0) return null;
            _exclusive = true;
            return new Lease(this, update: false);
        }
    }

    internal IDisposable? TryEnterUpdate()
    {
        lock (_gate)
        {
            if (_exclusive) return null;
            _updates++;
            return new Lease(this, update: true);
        }
    }

    private sealed class Lease(LauncherPortOperation owner, bool update) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (update) owner._updates--;
                else owner._exclusive = false;
            }
        }
    }
}
