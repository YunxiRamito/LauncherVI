namespace LauncherVI;

// Business identities are stable even when the source lives in a legacy directory.
internal enum ModuleId
{
    Account, GameLaunch, Save, Workshop, Mod, Repository, Theme, Plugin, Update, AI, Connection, Widgets
}

// One manager per window. A module can register work and cleanup, but only the host stops the window.
internal sealed class ModuleManager : IDisposable
{
    private readonly Action<ModuleFault> _log;
    private readonly Queue<(ModuleLifetime Owner, string Name, Action Stop)> _shutdown = new();
    private readonly Dictionary<ModuleId, ModuleLifetime> _modules;
    private Task? _cancellation;
    private bool _closed;

    internal ModuleManager(Action<ModuleFault> log)
    {
        _log = log;
        Core = new(this, null);
        _modules = Enum.GetValues<ModuleId>().ToDictionary(id => id, id => new ModuleLifetime(this, id));
    }

    internal ModuleLifetime Core { get; }
    internal ModuleLifetime Account => _modules[ModuleId.Account];
    internal ModuleLifetime GameLaunch => _modules[ModuleId.GameLaunch];
    internal ModuleLifetime Save => _modules[ModuleId.Save];
    internal ModuleLifetime Workshop => _modules[ModuleId.Workshop];
    internal ModuleLifetime Mod => _modules[ModuleId.Mod];
    internal ModuleLifetime Repository => _modules[ModuleId.Repository];
    internal ModuleLifetime Theme => _modules[ModuleId.Theme];
    internal ModuleLifetime Plugin => _modules[ModuleId.Plugin];
    internal ModuleLifetime Update => _modules[ModuleId.Update];
    internal ModuleLifetime AI => _modules[ModuleId.AI];
    internal ModuleLifetime Connection => _modules[ModuleId.Connection];
    internal ModuleLifetime Widgets => _modules[ModuleId.Widgets];

    internal CancellationToken Token => Core.Token;
    internal Task Cancellation => _cancellation ?? Task.CompletedTask;
    internal bool Closed => _closed;
    internal bool Stopping => _closed || Token.IsCancellationRequested;
    internal ModuleHealth[] Snapshot() => _modules.Values.Select(module => module.Health).ToArray();

    internal void Register(ModuleLifetime owner, string name, Action stop)
    {
        if (_closed) owner.Cleanup(name, stop);
        else _shutdown.Enqueue((owner, name, stop));
    }

    internal void Report(ModuleFault fault)
    {
        try { _log(fault); }
        catch (Exception) { /* A failing diagnostic sink must not interrupt dispatch or shutdown. */ }
    }

    // CancelAsync marks the token immediately and runs registered callbacks off the UI thread.
    internal void RequestStop() =>
        _cancellation ??= Task.WhenAll(_modules.Values.Prepend(Core).Select(owner => owner.CancelAsync()));

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        // Keep registration order across modules. Some consumers must detach before their source stops.
        while (_shutdown.TryDequeue(out var step))
            step.Owner.Cleanup(step.Name, step.Stop);
        RequestStop();
    }
}
