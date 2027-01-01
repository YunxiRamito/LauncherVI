using System.IO;

namespace LauncherVI;

internal static class WorkshopRegistryWatch
{
    internal static async Task StartAsync(ModuleLifetime lifetime, string directory, Action notify)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        var token = lifetime.Token;
        var watcher = await Task.Run(() =>
        {
            if (!Directory.Exists(directory)) return null;
            var source = new FileSystemWatcher(directory, "workshop-installed.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
            };
            void Signal(object sender, FileSystemEventArgs args)
            {
                if (!token.IsCancellationRequested) lifetime.Cleanup("registry.notify", notify);
            }
            source.Created += Signal;
            source.Changed += Signal;
            source.Deleted += Signal;
            source.Renamed += Signal;
            return source;
        }, token);
        if (watcher == null) return;
        lifetime.OnClose("registry.dispose", watcher.Dispose);
        if (!token.IsCancellationRequested) watcher.EnableRaisingEvents = true;
    }
}

internal sealed class ModChangeQueue(ModuleLifetime lifetime, Func<Action, bool> dispatch, Action notify)
{
    private int _queued;

    internal void Signal()
    {
        if (lifetime.Token.IsCancellationRequested || Interlocked.Exchange(ref _queued, 1) != 0) return;
        _ = lifetime.CompleteAsync("mod.queue", async () =>
        {
            bool accepted = false;
            try
            {
                await Task.Delay(80, lifetime.Token).ConfigureAwait(false);
                accepted = dispatch(() =>
                {
                    Volatile.Write(ref _queued, 0);
                    lifetime.TryRun("mod.bridge", notify);
                });
            }
            finally { if (!accepted) Volatile.Write(ref _queued, 0); }
        });
    }
}
