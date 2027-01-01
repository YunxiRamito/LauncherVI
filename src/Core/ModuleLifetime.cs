namespace LauncherVI;

// Registration and dispatch belong to the UI thread. Completions can report from any thread.
internal sealed class ModuleLifetime(ModuleManager manager, ModuleId? id, CancellationTokenSource stop) : IModuleCompletion
{
    internal ModuleLifetime(ModuleManager manager, ModuleId? id) : this(manager, id, new()) { }

    private readonly HashSet<string> _starts = new(StringComparer.Ordinal);
    private readonly object _healthLock = new();
    private ModuleHealth _health = new(id, 0, 0, null);

    internal ModuleHealth Health { get { lock (_healthLock) return _health; } }
    internal CancellationToken Token { get; } = stop.Token;

    internal async Task CancelAsync()
    {
        try { await stop.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { Report("lifetime.cancel", error); }
        finally { stop.Dispose(); }
    }

    internal bool Start(string name, Action start)
    {
        ObjectDisposedException.ThrowIf(manager.Closed, this);
        if (manager.Stopping) return false;
        if (!_starts.Add(name)) throw new InvalidOperationException(name);
#if MODULE_FAULT_TESTS
        if (Environment.GetEnvironmentVariable("LAUNCHER_VI_FAIL_START") == name)
            return Run(name, () => throw new InvalidOperationException("Injected startup failure"));
#endif
        if (!Run(name, start)) return false;
        lock (_healthLock) _health = _health with { Started = _health.Started + 1 };
        return true;
    }

    internal void OnClose(string name, Action stop) => manager.Register(this, name, stop);
    internal void Cleanup(string name, Action stop) => Run(name, stop);

    internal Task RunBackgroundAsync(string name, Func<CancellationToken, Task> work) =>
        RunAsync(name, () => Task.Run(() => work(Token), Token));

    internal Task RunAsync(string name, Func<Task> work) =>
        manager.Stopping ? Task.CompletedTask : CompleteAsync(name, work);

    public async Task CompleteAsync(string name, Func<Task> work)
    {
        try { await work().ConfigureAwait(true); }
        catch (OperationCanceledException) { /* The operation owns its cancellation result. */ }
        catch (Exception error) { Report(name, error); }
    }

    internal Task CancelOwnedAsync(string name, ref CancellationTokenSource? source)
    {
        var previous = source;
        source = null;
        if (previous is null) return Task.CompletedTask;
        return CompleteAsync(name, async () =>
        {
            try { await previous.CancelAsync().ConfigureAwait(false); }
            finally { previous.Dispose(); }
        });
    }

    public Task ObserveAsync(string name, Task work) => CompleteAsync(name, () => work);

    internal bool TryRun(string name, Action action)
    {
        if (manager.Stopping) return false;
#if MODULE_FAULT_TESTS
        if (name.StartsWith("account.", StringComparison.Ordinal) &&
            Environment.GetEnvironmentVariable("LAUNCHER_VI_FAIL_START") == name && _starts.Add(name))
            return Run(name, () => throw new InvalidOperationException("Injected account failure"));
#endif
        return Run(name, action);
    }

    private bool Run(string name, Action action)
    {
        try { action(); return true; }
        catch (Exception error) { Report(name, error); return false; }
    }

    internal void Report(string name, Exception error)
    {
        var fault = new ModuleFault(id, name, error.GetType().Name);
        lock (_healthLock)
            _health = _health with { Failures = _health.Failures + 1, LastFailure = fault };
        manager.Report(fault);
    }
}
