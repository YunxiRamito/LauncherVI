using System.Diagnostics;
using LauncherVI;
using LauncherVI.Engine;

internal static class DarnerStartChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string repo = "TrustNo1/Darner";
        string root = Path.Combine(Environment.GetEnvironmentVariable("GTAVI_TMP") ?? AppContext.BaseDirectory,
            "darner probe " + Guid.NewGuid().ToString("N"));
        string entry = Path.Combine(root, "darner.exe");
        string game = Path.Combine(root, "native", "darner.exe");
        var play = new LaunchPlan { Exe = entry, Args = ["run", "game.exe", "--execute"] };
        var parents = new Dictionary<int, int>();
        DarnerNative? Create(string version = "20261230_1", string id = repo, LaunchPlan? plan = null) =>
            DarnerNative.Create(id, version, plan ?? play, () => parents);
        check(Create("20261223_1") == null && Create(id: "other/Darner") == null &&
            Create(plan: new() { Exe = entry, Args = ["native-prepare"] }) == null &&
            Create(plan: new() { Exe = Path.Combine(root, "other.exe"), Args = play.Args }) == null &&
            Create("20261224_4", plan: new() { Exe = entry, Args = play.Args, Env = { ["DARNER_ENGINE"] = "Classic" } }) == null,
            "Darner routing leaves unrelated games, precompile and Classic alone");
        check(Create("20261224_1") == null && Create("20261224_2") == null && Create("20261224_3") == null &&
            Create("20261224_4", plan: new() { Exe = entry, Args = ["run", "--execute", "game.exe"] }) != null &&
            Create("20261224_4", plan: new() { Exe = entry, Args = ["run", "game.exe", "--execute", "--strict"] }) == null &&
            Create("20261225_1", plan: new() { Exe = entry, Args = play.Args, Env = { ["DARNER_ENGINE"] = "Classic" } }) != null,
            "native CLI starts at 20261224_4, Classic is removed from 20261225_1");
        var probe = Create()!;
        probe.ObserveText("step 1 1 native.step.programs not-a-count 200");
        var preparing = Create("20270101_1")!;
        preparing.ObserveText("native         the launcher is shown (its switch, or DARNER_LAUNCHER=0, leaves it out)");
        check(!preparing.Matches(game, 1, 1, 12, 10, 15), "the Darner settings window uses the game image");
        preparing.ObserveText("native         the launcher: Play([])");
        check(preparing.Matches(game, 1, 1, 12, 10, 15), "the wrapper can hand off after settings close");
        preparing.ObserveText("step 1 1 native.step.programs 350 26422");
        check(preparing.CancelledBeforeGame(0) && !preparing.CancelledBeforeGame(1) && !probe.CancelledBeforeGame(0),
            "only a clean exit during preparation counts as cancelled");
        preparing.ObserveText("steps done");
        preparing.ObserveText("step 1 1 preload.step.build 500 1000 7000 99000");
        check(preparing.CancelledBeforeGame(0), "closing the pipeline window also cancels the launch");
        preparing.ObserveText("native         " + game);
        check(!preparing.CancelledBeforeGame(0), "an early exit after game spawn is not a user cancellation");
        check(probe.Directory == root && probe.Matches(game, 1, 1, 12, 10, 15) &&
            !probe.Matches(game, 1, 2, 12, 10, 15) && !probe.Matches(game, 1, 1, 9, 10, 15) &&
            !probe.Matches(game, 1, 1, 16, 10, 15) && !probe.Matches(entry, 1, 1, 12, 10, null) &&
            !probe.Matches(Path.Combine(root, "mods", "native", "darner.exe"), 1, 1, 12, 10, null) &&
            !probe.Matches(Path.Combine(root, "native", "darner-native.exe"), 1, 1, 12, 10, null) &&
            probe.Matches(entry, 1, 1, 12, 10, 15, replacement: true),
            "Darner requires exact path, direct parent and creation within the wrapper lifetime");
        using var local = Process.GetCurrentProcess();
        probe.ObserveText("native         " + game);
        check(await probe.ObserveAsync(local, default, TimeSpan.Zero) == null && probe.ParentPid == null,
            "timeout and path output alone cannot produce a game");
        try
        {
            await probe.ObserveAsync(local, new CancellationToken(true));
            throw new InvalidOperationException("Darner ignored cancellation");
        }
        catch (OperationCanceledException) { check(true, "Darner probe honours cancellation"); }

        int starts = 0, exits = 0;
        var sessions = new LaunchSessions(TimeProvider.System, _ => { }, _ => starts++, _ => exits++, _ => { });
        var classic = Create("20261224_4")!;
        classic.ObserveText("native         not used: the settings say classic; the game starts the classic way");
        var direct = sessions.Begin(new() { RepositoryId = repo });
        var result = await GameProcessHandoff.StartAsync(direct, Process.GetCurrentProcess,
            (wrapper, token) => classic.ObserveAsync(wrapper, token), direct.Abandoned,
            default, TimeProvider.System, darner: classic);
        check(result?.Process.Id == Environment.ProcessId && direct.Process == result.Value.Process && classic.ParentPid == null,
            "Classic fallback preserves the original handle and does not bind a native log");
        direct.Finish(0);

        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(AppContext.BaseDirectory, "GameExitChecks.exe"))) return;
        // This test's own apphost doubles as a windowless game. There is no installed
        // game, no system executable copy and no external process is ever stopped.
        try
        {
            string native = Path.GetDirectoryName(game)!;
            Directory.CreateDirectory(native);
            foreach (string destination in new[] { native, root })
            foreach (string suffix in new[] { ".exe", ".dll", ".runtimeconfig.json", ".deps.json" })
            {
                string name = "GameExitChecks" + suffix;
                File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(destination, suffix == ".exe" ? "darner.exe" : name));
            }
            DarnerPreloadWindowChecks.Run(entry, check);
            static Process Start(string image) => Process.Start(new ProcessStartInfo(image)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                ArgumentList = { "--darner-probe" }
            })!;
            using (var closed = Process.Start(new ProcessStartInfo(entry)
            {
                UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--exit-probe", "0" }
            })!)
            {
                await closed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var interrupted = Create("20270101_1")!;
                interrupted.ObserveText("step 1 1 native.step.programs 350 26422");
                try
                {
                    await interrupted.ObserveAsync(closed, default);
                    throw new InvalidOperationException("Darner preparation quit was reported as a missing game");
                }
                catch (OperationCanceledException)
                {
                    check(interrupted.ParentPid == null, "closing preparation never transfers ownership or starts a game");
                }
            }
            using var wrapper = Start(entry);
            using var replacement = Start(entry);
            using var child = Start(game);
            try
            {
                // Model the snapshots at a forced self-update: only this synthetic
                // parent map is injected, image paths and process times are real.
                parents[replacement.Id] = wrapper.Id;
                parents[child.Id] = replacement.Id;
                wrapper.StandardInput.Close();
                await wrapper.WaitForExitAsync();
                check(await Create()!.ObserveAsync(wrapper, default) == null,
                    "a same-image helper cannot be mistaken for a self-update");
                var attempt = sessions.Begin(new() { RepositoryId = repo });
                var observer = Create("20270101_1")!;
                observer.ObserveText("native         the new darner.exe begins in this one's place");
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var started = await GameProcessHandoff.StartAsync(attempt, () => wrapper,
                    (outer, token) => observer.ObserveAsync(outer, token), attempt.Abandoned,
                    limit.Token, TimeProvider.System, darner: observer);
                check(starts == 2 && observer.ParentPid == replacement.Id && started?.Process.Id == child.Id &&
                    started?.StartedAt.UtcDateTime == child.StartTime.ToUniversalTime() &&
                    sessions.PlanStop(false, false, false, 1, _ => true, 0)?.Target?.Id == child.Id,
                    "windowless Darner child owns timestamps, stop and launch notification");
                replacement.StandardInput.Close();
                await replacement.WaitForExitAsync(limit.Token);
                check(sessions.Current?.Id == child.Id && !child.HasExited && exits == 1,
                    "both outer processes can exit without settling the native game");
                child.StandardInput.Close();
                var observed = await GameExitObservation.ReadAsync(attempt.Process!, entry, limit.Token);
                await child.WaitForExitAsync(limit.Token);
                check(observed?.Code == 37, $"Darner windowless exit: observed={observed?.Code} actual={child.ExitCode}");
                check(attempt.Finish(37) && !attempt.Finish(0) && starts == 2 && exits == 2 && sessions.Current == null,
                    "only the child's exit code settles the Darner attempt exactly once");
                parents.Clear();
                check(await Create()!.ObserveAsync(child, limit.Token) == null, "early wrapper exit without a game");
            }
            finally
            {
                replacement.StandardInput.Close();
                child.StandardInput.Close();
                await Task.WhenAll(replacement.WaitForExitAsync(), child.WaitForExitAsync());
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
