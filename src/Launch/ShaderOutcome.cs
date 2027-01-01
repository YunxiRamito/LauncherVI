namespace LauncherVI;

internal enum PrecompileOutcome { Aborted, Succeeded, Skipped, SkippedByUser }

// The skip button owns only this compiler. Closing the window, stopping the launch
// or cancelling the task must still win, even while the compiler is shutting down.
internal sealed class ShaderCancellation(CancellationToken launch, CancellationToken task, bool required) : IDisposable
{
    private readonly CancellationTokenSource _compiler = CancellationTokenSource.CreateLinkedTokenSource(launch, task);
    private bool _skipped;
    private bool _closed;
    internal CancellationToken Token => _compiler.Token;
    internal bool CanContinue => !_closed && _skipped && !launch.IsCancellationRequested && !task.IsCancellationRequested;

    internal void Skip()
    {
        if (_closed || required || _compiler.IsCancellationRequested) return;
        _skipped = true;
        _ = Engine.LauncherJob.SignalCancellationAsync(_compiler);
    }

    public void Dispose()
    {
        _closed = true;
        _compiler.Dispose();
    }
}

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
