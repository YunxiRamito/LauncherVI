using LauncherVI;

internal static class CoreChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var faults = new List<ModuleFault>();
        using var host = new ModuleManager(fault =>
        {
            faults.Add(fault);
            throw new IOException("broken log sink");
        });
        ModuleLifetime[] scopes = [host.Account, host.GameLaunch, host.Save, host.Workshop, host.Mod,
            host.Repository, host.Theme, host.Plugin, host.Update, host.AI, host.Connection, host.Widgets];
        string[] expected = ["Account", "GameLaunch", "Save", "Workshop", "Mod", "Repository",
            "Theme", "Plugin", "Update", "AI", "Connection", "Widgets"];
        check(scopes.Select(s => s.Health.Module.ToString()).SequenceEqual(expected) &&
            host.Snapshot().Length == expected.Length, "one distinct scope for each business module");
        check(scopes.All(s => s.Start("initialize", () => { })) &&
            host.Snapshot().All(s => s.Started == 1 && s.Failures == 0), "startup names are local to each module");
        try { host.Save.Start("initialize", () => { }); throw new Exception("duplicate start allowed"); }
        catch (InvalidOperationException) { check(true, "duplicate start rejected within one module"); }

        foreach (bool failFirst in new[] { true, false })
        {
            var changed = new ModuleEvent<int>();
            var values = new List<int>();
            var bad = failFirst ? host.Plugin : host.AI;
            var good = failFirst ? host.AI : host.Plugin;
            void SubscribeBad() => changed.Subscribe(bad, "account.changed", _ => throw new IOException("sensitive value"));
            void SubscribeGood() => changed.Subscribe(good, "account.changed", values.Add);
            if (failFirst) { SubscribeBad(); SubscribeGood(); }
            else { SubscribeGood(); SubscribeBad(); }
            changed.Publish(1);
            changed.Publish(2);
            check(values.SequenceEqual([1, 2]) && bad.Health.Failures == 2 &&
                bad.Health.LastFailure == new ModuleFault(bad.Health.Module, "account.changed", nameof(IOException)),
                $"faulting subscriber and logger preserve the other receiver, first={failFirst}");
        }
        check(faults.Count == 4 && faults.All(f => !f.ToString().Contains("sensitive value")) &&
            host.Account.Health.Failures == 0, "faults are attributed to recipients without exception text");
        CheckNestedEvents(check);
        await CheckDashboardAsync(check);
        foreach (bool failProbe in new[] { true, false })
        {
            using var window = new ModuleManager(_ => throw new IOException());
            var closed = new ModuleEvent<EventArgs>();
            int completed = 0;
            void Receive(bool fail)
            {
                if (fail) throw new IOException();
                completed++;
            }
            closed.Subscribe(window.Connection, "settings.stop-probe", _ => Receive(failProbe));
            closed.Subscribe(window.Core, "settings.restore", _ => Receive(!failProbe));
            closed.Subscribe(window.GameLaunch, "settings.availability", _ => completed++);
            closed.Publish(EventArgs.Empty);
            window.Dispose();
            closed.Publish(EventArgs.Empty);
            check(completed == 2, $"settings close isolates connection and shell and stops delivery, failProbe={failProbe}");
        }
        var before = host.Snapshot();
        var ongoing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = host.Update.RunAsync("refresh", () => ongoing.Task);
        host.RequestStop();
        int starts = 0;
        await host.Update.RunAsync("late", () => { starts++; return Task.CompletedTask; });
        check(!host.Update.Start("late", () => starts++) && !host.Update.TryRun("late", () => starts++) &&
            starts == 0 && scopes.All(s => s.Token.IsCancellationRequested), "stop closes new work before disposal");
        ongoing.SetException(new IOException());
        await completion;
        check(host.Update.Health.Failures == 1 && before.Single(s => s.Module == ModuleId.Update).Failures == 0,
            "health snapshots remain stable after a late fault");
        int releases = 0;
        host.Mod.OnClose("owner", () => releases++);
        host.Dispose();
        host.Dispose();
        await host.GameLaunch.CompleteAsync("report", () => throw new IOException());
        await host.GameLaunch.CompleteAsync("snapshot", () => { releases++; return Task.CompletedTask; });
        check(releases == 2 && host.GameLaunch.Health.Failures == 1, "owned work finishes even after teardown");

        using var next = new ModuleManager(_ => { });
        var signal = new ModuleEvent<int>();
        signal.Subscribe(next.Workshop, "stop", _ => next.RequestStop());
        signal.Subscribe(next.Save, "refresh", _ => starts++);
        signal.Publish(3);
        check(starts == 0 && next.Snapshot().All(m => m.Failures == 0), "reentrant stop cuts off delivery without leaking window state");
    }

    private static async Task CheckDashboardAsync(Action<bool, string> check)
    {
        var fault = new TaskCompletionSource<ModuleFault>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var window = new ModuleManager(error => fault.TrySetResult(error));
        var refresh = new DashboardRefresh(window.Widgets);
        var values = new List<string?>();
        var old = new TaskCompletionSource<string>();
        var first = refresh.RunAsync(token =>
        {
            token.Register(() => throw new IOException());
            return old.Task;
        }, values.Add);
        await refresh.RunAsync(_ => Task.FromResult("current"), values.Add);
        old.SetResult("stale");
        await first;
        var error = await fault.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check(values.SequenceEqual(["current"]) && error.Module == ModuleId.Widgets,
            "dashboard ignores superseded data and isolates cancellation faults");
        await refresh.RunAsync(_ => Task.FromException<string>(new IOException()), values.Add);
        check(values.SequenceEqual(["current", null]), "dashboard publishes offline state after fetch failure");
        var pending = new TaskCompletionSource<string>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = refresh.RunAsync(token =>
        {
            token.Register(() => stopped.TrySetResult());
            return pending.Task;
        }, values.Add);
        window.RequestStop();
        check(await Task.WhenAny(stopped.Task, Task.Delay(2000)) == stopped.Task, "dashboard observes stop before disposal");
        window.Dispose();
        pending.SetResult("late");
        await closing;
        await refresh.RunAsync(_ => Task.FromResult("closed"), values.Add);
        check(values.Count == 2, "dashboard rejects late refresh and work after close");
    }

    private static void CheckNestedEvents(Action<bool, string> check)
    {
        using var source = new ModuleManager(_ => { });
        using var closed = new ModuleManager(_ => { });
        var changes = new ModuleEvent<int>();
        List<int> progress = [], inventory = [], subscribedLater = [];
        int retiredCalls = 0;
        changes.Subscribe(source.Workshop, "progress", value =>
        {
            progress.Add(value);
            if (value != 1) return;
            // A synchronous refresh may publish the next snapshot while the current
            // one is still being delivered to the other modules.
            changes.Publish(2);
            changes.Subscribe(source.Theme, "late-theme", subscribedLater.Add);
            changes.Publish(3);
            closed.Dispose();
        });
        changes.Subscribe(closed.Widgets, "retired", _ => retiredCalls++);
        changes.Subscribe(source.Plugin, "bad", value =>
        {
            if (value == 2) throw new IOException();
        });
        changes.Subscribe(source.Mod, "inventory", inventory.Add);
        changes.Publish(1);
        changes.Publish(4);
        check(progress.SequenceEqual([1, 2, 3, 4]) && inventory.SequenceEqual(progress),
            "nested notifications never overwrite newer inventory with an older snapshot");
        check(retiredCalls == 0 && source.Plugin.Health.Failures == 1 && source.Mod.Health.Failures == 0,
            "nested delivery honors teardown and isolates the failed receiver");
        check(subscribedLater.SequenceEqual([3, 4]), "a new subscriber only receives events published after attachment");
    }
}
