namespace LauncherVI.Engine;

/// <summary>
/// Launches and other port mutations are exclusive. Update batches can share the
/// installation with other update batches, using per-repository locks for writes.
/// Never queue a stale UI request or transfer ownership on cancellation or timeout.
/// </summary>
internal sealed class LauncherPortOperation
{
    private readonly object _gate = new();
    private Lease? _exclusive;
    private Lease? _launchWrite;
    private int _updates;

    internal bool IsBusy
    {
        get { lock (_gate) return _exclusive != null || _launchWrite != null || _updates != 0; }
    }

    internal IDisposable? TryEnter()
    {
        lock (_gate)
        {
            if (_exclusive != null || _launchWrite != null || _updates != 0) return null;
            return _exclusive = new Lease(this, update: false);
        }
    }

    // Only the actual launch owner can lend its lease to a single save write.
    // Keep other operations out through rollback even if launch is cancelled.
    internal IDisposable? TryEnterLaunchWrite(IDisposable operation)
    {
        lock (_gate)
        {
            if (_exclusive == null || !ReferenceEquals(operation, _exclusive) || _launchWrite != null) return null;
            return _launchWrite = new Lease(this, update: false);
        }
    }

    internal IDisposable? TryEnterUpdate()
    {
        lock (_gate)
        {
            if (_exclusive != null || _launchWrite != null) return null;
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
                else if (ReferenceEquals(this, owner._launchWrite)) owner._launchWrite = null;
                else owner._exclusive = null;
            }
        }
    }
}
