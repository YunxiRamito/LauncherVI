using LauncherVI;

internal static class TrayLifetimeChecks
{
    private sealed class Resource(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        foreach (string mode in new[] { "reject", "throw", "duplicate", "close", "exit" })
        {
            var calls = new List<string>();
            using var manager = new ModuleManager(_ => { });
            manager.RequestStop();
            var tray = new TrayLifetime();
            void Step(string step)
            {
                calls.Add(step);
                if (mode == step) throw new IOException();
            }
            tray.QueueExit(manager.Core, finish =>
            {
                if (mode == "reject") return false;
                if (mode == "throw") throw new IOException();
                finish();
                finish();
                return mode != "duplicate";
            }, () => Step("close"), () => Step("exit"), () => Step("fallback"));
            check(calls.SequenceEqual(["close", "exit", "fallback"]), "tray exit " + mode);
        }

        foreach (string fault in new[] { "timer", "menu", "icon" })
        {
            var calls = new List<string>();
            using var manager = new ModuleManager(_ => throw new IOException());
            var tray = new TrayLifetime();
            void Step(string name)
            {
                calls.Add(name);
                if (fault == name) throw new IOException();
            }
            void Close() => tray.Close(manager.Core, () => Step("timer"),
                new Resource(() => { Close(); Step("menu"); }), new Resource(() => Step("icon")));
            manager.RequestStop();
            Close();
            Close();
            check(calls.SequenceEqual(["timer", "menu", "icon"]) && manager.Core.Health.Failures == 1,
                $"tray shutdown isolates {fault} failure and reentry");
        }

        foreach (string action in new[] { "restore", "cancel", "close", "replace", "idle" })
        {
            using var manager = new ModuleManager(_ => { });
            var tray = new TrayLifetime();
            using var gate = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int trims = 0;
            var pending = tray.ReleaseAsync(manager.Token, () =>
            {
                started.SetResult();
                if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            }, _ => Interlocked.Increment(ref trims));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (action == "restore") tray.Restore();
            if (action == "cancel") manager.RequestStop();
            if (action == "close") tray.Close(manager.Core, () => { }, null, null);
            if (action == "replace") await tray.ReleaseAsync(manager.Token, () => { }, _ => Interlocked.Increment(ref trims));
            gate.Set();
            await pending;
            check(trims == (action is "idle" or "replace" ? 1 : 0), $"tray memory release {action}");
        }
    }
}
