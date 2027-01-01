namespace LauncherVI;

internal enum PrecompileOutcome { Aborted, Succeeded, Skipped }

internal static class ShaderOutcome
{
    internal static PrecompileOutcome Resolve(bool success, bool required, CancellationToken token)
    {
        if (token.IsCancellationRequested) return PrecompileOutcome.Aborted;
        if (success) return PrecompileOutcome.Succeeded;
        return required ? PrecompileOutcome.Aborted : PrecompileOutcome.Skipped;
    }
}

// All callbacks run on the launch synchronization context.
internal sealed class ShaderSession(Func<bool> current, CancellationToken token) : IDisposable
{
    private bool _finished;
    internal bool Active => !_finished && !token.IsCancellationRequested && current();
    internal void Check()
    {
        if (!Active) throw new OperationCanceledException(token);
    }
    public void Dispose() => _finished = true;
}
