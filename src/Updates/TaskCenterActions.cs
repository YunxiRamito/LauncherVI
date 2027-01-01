namespace LauncherVI;

internal enum TitleUpdateKind { Launcher, Repositories, Mods, Plugins, Settings }

// Window dispatcher owns the pending actions. Different update sources can progress independently.
internal sealed class TaskCenterActions
{
    private readonly HashSet<TitleUpdateKind> _active = [];

    internal Task RunAsync(ModuleManager modules, TitleUpdateKind kind, Func<Task> show)
    {
        var owner = kind switch
        {
            TitleUpdateKind.Repositories => modules.Repository,
            TitleUpdateKind.Mods => modules.Workshop,
            TitleUpdateKind.Plugins => modules.Plugin,
            _ => modules.Update
        };
        return owner.RunAsync($"task-center.{kind}", async () =>
        {
            if (!_active.Add(kind)) return;
            try { await show(); }
            finally { _active.Remove(kind); }
        });
    }
}
