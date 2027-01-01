using LauncherVI;

internal static class DirectoryChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var modules = new ModuleManager(_ => { });
            var command = new GameDirectoryCommand();
            int opens = 0, settings = 0;
            Task Run(string path, Func<string, bool>? exists = null) => command.RunAsync(() => path,
                _ => opens++, () => { settings++; return Task.CompletedTask; }, modules.GameLaunch.Token, exists);
            using var release = new ManualResetEventSlim();
            var slow = Run(root.FullName, _ => release.Wait(5000));
            await Run(root.FullName);
            release.Set();
            await slow;
            await Run(Path.Combine(root.FullName, "missing"));
            check(opens == 1 && settings == 1, "directory command rejects older same-path request");

            using var changed = new SemaphoreSlim(0);
            int calls = 0;
            var queue = new ModChangeQueue(modules.Mod, notify =>
            {
                switch (Interlocked.Increment(ref calls))
                {
                    case 1: return false;
                    case 2: throw new IOException();
                    default: notify(); return true;
                }
            }, () => changed.Release());
            for (int i = 0; i < 3; i++)
            {
                queue.Signal();
                queue.Signal();
                await Task.Delay(160);
            }
            check(calls == 3 && changed.Wait(0), "mod queue coalesces and recovers after rejection and fault");
            await WorkshopRegistryWatch.StartAsync(modules.Workshop, root.FullName, queue.Signal);
            string registry = Path.Combine(root.FullName, "workshop-installed.json");
            File.WriteAllText(registry, "[]");
            check(await changed.WaitAsync(3000), "registry creation observed");
            string moved = registry + ".tmp";
            File.Move(registry, moved);
            check(await changed.WaitAsync(3000), "registry rename observed");
            File.Move(moved, registry);
            check(await changed.WaitAsync(3000), "registry replacement observed");
            File.Delete(registry);
            check(await changed.WaitAsync(3000), "registry deletion observed");
            release.Reset();
            var pending = Run(root.FullName, _ => release.Wait(5000));
            queue.Signal();
            modules.Dispose();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (OperationCanceledException) { }
            finally { release.Set(); }
            File.WriteAllText(registry, "[]");
            check(pending.IsCanceled && !await changed.WaitAsync(220), "close cancels directory checks and pending registry notifications");
        }
        finally { root.Delete(true); }
    }
}
