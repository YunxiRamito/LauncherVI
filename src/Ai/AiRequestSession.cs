using Snapshot = LauncherVI.LauncherSessionState.Snapshot;

namespace LauncherVI.Ai;

internal static partial class AiProtocolClient
{
    internal delegate Task<bool> RenewSession(Snapshot login, CancellationToken token);

    // One retry budget per operation, shared across all candidate origins.
    internal sealed class RequestSession(Snapshot login, RenewSession? renew,
        Func<Snapshot, string?> access, CancellationToken cancellation)
    {
        private bool _attempted;

        internal string RequireCurrent()
        {
            cancellation.ThrowIfCancellationRequested();
            return access(login) ?? throw new OperationCanceledException(cancellation);
        }

        internal async ValueTask<string?> RetryAsync(int status)
        {
            RequireCurrent();
            if (status != 401 || _attempted || renew is null) return null;
            _attempted = true;
            bool renewed = await renew(login, cancellation).ConfigureAwait(false);
            string current = RequireCurrent();
            return renewed ? current : null;
        }
    }
}
