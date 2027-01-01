namespace LauncherVI;

// Cancellation tokens are process-local. Each online frame binds one pair of tokens.
internal sealed class WorkerNetworkSession
{
    private sealed record Binding(Guid Id, CancellationToken Token);
    private volatile Binding? _current;

    internal void Bind(Guid id, CancellationToken token) =>
        _current = id == Guid.Empty || token.IsCancellationRequested ? null : new(id, token);

    internal Guid Identify(CancellationToken token) =>
        _current is { } current && current.Token == token && !token.IsCancellationRequested
            ? current.Id : Guid.Empty;

    internal bool Matches(Guid id, CancellationToken token) => id != Guid.Empty && Identify(token) == id;
}
