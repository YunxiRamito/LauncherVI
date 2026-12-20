using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

// Older launchers expose only IHttpAccess. The bundled widget can additionally follow the
// current launcher's network lifetime without a shared plugin API revision.
internal sealed class DanmakuNetwork : IObserver<CancellationToken>, IDisposable
{
    private readonly object _gate = new();
    private readonly IDisposable? _subscription;
    private CancellationToken _session;
    private TaskCompletionSource? _resume;

    internal DanmakuNetwork(IHttpAccess http)
    {
        _subscription = (http as IObservable<CancellationToken>)?.Subscribe(this);
    }

    internal CancellationToken Session { get { lock (_gate) return _session; } }

    internal async Task<CancellationToken> WaitAsync(CancellationToken lifetime)
    {
        while (true)
        {
            lifetime.ThrowIfCancellationRequested();
            Task wait;
            lock (_gate)
            {
                if (!_session.IsCancellationRequested) return _session;
                _resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _resume.Task;
            }
            await wait.WaitAsync(lifetime).ConfigureAwait(false);
        }
    }

    public void OnNext(CancellationToken value)
    {
        lock (_gate)
        {
            _session = value;
            if (value.IsCancellationRequested) return;
            _resume?.TrySetResult();
            _resume = null;
        }
    }

    public void OnCompleted() => Dispose();
    public void OnError(Exception error) => Dispose();
    public void Dispose() => _subscription?.Dispose();
}
