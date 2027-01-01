using System.IO.Compression;
using LauncherVI.Engine;

internal static class SaveActivationChecks
{
    private const string Slot = "SARC0015~f3ad35e1a05a7da0";

    private sealed class Pump : SynchronizationContext
    {
        internal readonly System.Collections.Concurrent.BlockingCollection<Action> Queue = new();
        public override void Post(SendOrPostCallback callback, object? state) => Queue.Add(() => callback(state));
    }

    private static void LargeSlot(string root, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        const string repo = "test/large";
        var settings = new LauncherSettings();
        var game = Path.Combine(root, "runtime");
        var source = Path.Combine(root, "source");
        var current = fixture(game, Slot, "A");
        foreach (string path in new[] { current, fixture(source, Slot, "B") })
            using (var file = File.OpenWrite(path)) file.SetLength(32 * 1024 * 1024);
        settings.Saves.ActiveSlots[repo] = Slot;
        settings.Saves.PendingSlotSources[repo] = source;
        settings.Saves.BackupDir = Path.Combine(root, "archive");
        var previous = SynchronizationContext.Current;
        var pump = new Pump();
        using var queue = pump.Queue;
        int owner = Environment.CurrentManagedThreadId, writes = 0;
        bool Persist() { writes++; return Environment.CurrentManagedThreadId == owner; }
        try
        {
            SynchronizationContext.SetSynchronizationContext(pump);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var task = LauncherSaves.ApplyPendingSlotAsync(settings, repo, game, Persist);
            double first = timer.Elapsed.TotalMilliseconds, peak = 0;
            while (!task.IsCompleted)
            {
                if (!queue.TryTake(out var run, TimeSpan.FromSeconds(60))) throw new TimeoutException();
                timer.Restart();
                run();
                peak = Math.Max(peak, timer.Elapsed.TotalMilliseconds);
            }
            Console.WriteLine($"32MiB activation first={first:F1}ms longest callback={peak:F1}ms");
            using var result = File.OpenRead(current);
            check(task.GetAwaiter().GetResult() is { Ok: true } && writes == 2 && result.ReadByte() == 'B' &&
                result.Length == 32 * 1024 * 1024, "large slot applied with both writes on the owner thread");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    internal static void Run(string root, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        string work = Path.Combine(root, "activation");
        check(LauncherPaths.IsInside(root, LauncherPaths.DataDir), "activation checks stay inside the isolated data directory");
        {
            var selected = new LauncherSettings();
            const string repoId = "test/port";
            Func<bool> Pin() => LauncherVI.LaunchSavePreparation.TrackSelection(selected, repoId);
            var handoff = new LauncherVI.LaunchSaveSession(selected, repoId, () => true);
            check(handoff.ApplyAsync(live =>
            {
                live.Saves.Profile = 1;
                return Task.FromResult(true);
            }).GetAwaiter().GetResult() && handoff.Current(), "pin live selection after sync");
            selected.Saves.ActiveSlots["other/port"] = Slot;
            check(handoff.Current(), "handoff ignores other ports");
            selected.Saves.Profile = 2;
            check(!handoff.Current(), "recovery handoff rejects new live profile");
            var rejected = new LauncherVI.LaunchSaveSession(selected, repoId, () => true);
            check(!rejected.ApplyAsync(_ => Task.FromResult(false)).GetAwaiter().GetResult(), "failed sync blocks launch");
            check(!rejected.Current() && !rejected.ApplyAsync(_ => throw new Exception()).GetAwaiter().GetResult(),
                "rejected save session is retired");
            var once = new LauncherVI.LaunchSaveSession(selected, repoId, () => true);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstApply = once.ApplyAsync(_ => gate.Task);
            check(!once.ApplyAsync(_ => throw new Exception()).GetAwaiter().GetResult(), "save handoff rejects reentry");
            gate.SetResult(true);
            check(firstApply.GetAwaiter().GetResult() && !once.ApplyAsync(_ => throw new Exception()).GetAwaiter().GetResult(),
                "save activation cannot be replayed");
            selected.Saves.Profile = 0;
            var original = Pin();
            selected.Saves.ActiveSlots["other/port"] = Slot;
            check(original(), "other repository selection does not revoke handoff");
            selected.Saves.ActiveSlot = Slot;
            check(!original(), "changed active slot revokes handoff");
            var slotGuard = Pin();
            selected.Saves.PendingSlotSources[""] = work;
            check(!slotGuard(), "changed source revokes handoff");
            var sourceGuard = Pin();
            selected.Saves.PendingSlotActivations[""] = "pending";
            check(!sourceGuard(), "changed activation revokes handoff");
            var profileGuard = Pin();
            selected.Saves.Profile = 1;
            check(!profileGuard(), "changed profile revokes handoff");
        }
        if (Environment.GetEnvironmentVariable("VI_LARGE_SLOT") == "1")
            LargeSlot(Path.Combine(work, "large"), check, fixture);
        {
            var portable = new LauncherSettings();
            portable.Saves.Profile = Random.Shared.Next(100000000, int.MaxValue);
            portable.Saves.ActiveSlot = Slot;
            portable.Saves.Dir = Path.Combine(work, "original-profile");
            string sourceFile = fixture(portable.Saves.Dir, Slot, "legacy");
            var home = LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, portable.Saves.Profile);
            if (Path.Exists(home)) throw new IOException("Profile test requires a fresh directory");
            var destination = LauncherSaves.ProfileSaves(home);
            Directory.CreateDirectory(destination);
            try
            {
                var env = new Dictionary<string, string> { ["LARP_DATA_DIR"] = work, ["DARNER_HOME"] = work };
                var routed = LauncherVI.LaunchSavePreparation.ApplyAsync(portable, "Other/Port", env, "game.exe",
                    () => throw new Exception(), _ => throw new Exception(), () => true, default).GetAwaiter().GetResult();
                check(routed == default && env["DARNER_HOME"] == home && env["LARP_DATA_DIR"] == Path.Combine(home, "data")
                    && !Directory.EnumerateFileSystemEntries(destination).Any() && File.ReadAllText(sourceFile) == "legacy",
                    "custom launch routes both port layouts without migrating legacy slots");
            }
            finally
            {
                Directory.Delete(destination);
                Directory.Delete(Path.GetDirectoryName(destination)!);
                Directory.Delete(Path.Combine(home, "data"));
                Directory.Delete(home);
            }
        }
        var environment = new Dictionary<string, string>();
        var cancelled = new LauncherSettings();
        cancelled.Saves.Profile = 1;
        try
        {
            LauncherVI.LaunchSavePreparation.ApplyAsync(cancelled, "test", environment, "game.exe",
                () => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), () => true, new CancellationToken(true)).GetAwaiter().GetResult();
            throw new InvalidOperationException("cancelled save operation accepted");
        }
        catch (OperationCanceledException) { check(environment.Count == 0, "cancelled launch cannot route a profile"); }
        try
        {
            LauncherVI.LaunchSavePreparation.PrepareAsync(cancelled, "test", environment, "game.exe",
                () => throw new InvalidOperationException(), () => false, _ => { }, _ => { }, _ => { },
                _ => "", (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
                () => throw new InvalidOperationException(), default).GetAwaiter().GetResult();
            throw new InvalidOperationException("stale save operation accepted");
        }
        catch (OperationCanceledException) { check(environment.Count == 0, "stale settings cannot route a profile"); }
        check(new LauncherVI.LaunchSavePreparation(false, SaveOperationResult.Fail("", "SaveConflict")).CanSkip &&
            !new LauncherVI.LaunchSavePreparation(false, SaveOperationResult.Fail("", "WriteFailed")).CanSkip,
            "only recoverable save errors offer a skip");
        foreach (var path in new[] { "cancel", "profile", "targetFile", "source", "closed", "policy" })
        {
            const string repo = "test/backup";
            string dir = Path.Combine(work, "waiting", path);
            string origin = Path.Combine(dir, "origin"), game = Path.Combine(dir, "game");
            string targetFile = fixture(game, Slot, "A"), source = fixture(origin, Slot, "B");
            var settings = new LauncherSettings();
            settings.Saves.ActiveSlots[repo] = Slot;
            settings.Saves.PendingSlotSources[repo] = origin;
            settings.Saves.BackupDir = Path.Combine(dir, "archive");
            using var cancel = new CancellationTokenSource();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = Task.Run(() => LauncherSaves.Backup(settings, game, beforePublish: () =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                return null;
            }));
            int writes = 0;
            bool open = true;
            Task<SaveOperationResult?> pendingBackup;
            try
            {
                if (!entered.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                pendingBackup = LauncherSaves.ApplyPendingSlotAsync(settings, repo, game,
                    () => { writes++; return true; }, () => open, cancel.Token);
                check(!pendingBackup.IsCompleted, "activation yields while backup is busy " + path);
                if (path == "cancel") cancel.Cancel();
                if (path == "profile") settings.Saves.Profile++;
                if (path == "closed") open = false;
                if (path == "policy") settings.Saves.KeepBackups++;
                if (path is "targetFile" or "source")
                {
                    string file = path == "targetFile" ? targetFile : source;
                    var time = File.GetLastWriteTimeUtc(file);
                    File.WriteAllText(file, "C");
                    File.SetLastWriteTimeUtc(file, time);
                }
            }
            finally { release.Set(); }
            if (!holder.GetAwaiter().GetResult().Ok) throw new IOException("test backup failed");
            bool rejected;
            try { rejected = pendingBackup.GetAwaiter().GetResult() is { FailureOperation: "SaveConflict" } && (path is "targetFile" or "source"); }
            catch (OperationCanceledException) { rejected = path is not ("source" or "targetFile"); }
            check(rejected && writes == 0 && settings.Saves.PendingSlotActivations.Count == 0 &&
                File.ReadAllText(targetFile) == (path == "targetFile" ? "C" : "A"), "late backup cannot replace slot " + path);
        }
        foreach (var change in new[] { "cancel", "replace", "first-failed", "last-failed", "last-replaced" })
        {
            string dir = Path.Combine(work, "reentry", change);
            string origin = Path.Combine(dir, "origin"), game = Path.Combine(dir, "game");
            string live = fixture(game, Slot, "A");
            fixture(origin, Slot, "B");
            var settings = new LauncherSettings();
            settings.Saves.ActiveSlot = Slot;
            settings.Saves.BackupDir = Path.Combine(dir, "archive");
            LauncherSaves.QueueSlotSource(settings, "", origin);
            using var cancellation = new CancellationTokenSource();
            bool last = change.StartsWith("last-", StringComparison.Ordinal);
            int writes = 0;
            bool Persist()
            {
                if (++writes == 1 && last) return true;
                if (change == "cancel") cancellation.Cancel();
                else
                {
                    settings.Saves.PendingSlotSources[""] = dir;
                    settings.Saves.PendingSlotActivations[""] = "next";
                }
                return !change.EndsWith("failed", StringComparison.Ordinal);
            }
            bool rejected;
            try
            {
                rejected = LauncherSaves.ApplyPendingSlotAsync(settings, "test/port", game, Persist, token: cancellation.Token)
                    .GetAwaiter().GetResult()?.FailureOperation == "SavePersist" && change.EndsWith("failed", StringComparison.Ordinal);
            }
            catch (OperationCanceledException) { rejected = change is "cancel" or "replace" or "last-replaced"; }
            check(rejected && File.ReadAllText(live) == (last ? "B" : "A") && (change == "cancel" ||
                settings.Saves.PendingSlotActivations.GetValueOrDefault("") == "next" &&
                settings.Saves.PendingSlotSources.GetValueOrDefault("") == dir), $"activation reentry {change}");
        }
        foreach (var change in new[] { "source", "target", "stage" })
        {
            string dir = Path.Combine(work, "persist", change);
            string origin = Path.Combine(dir, "origin"), game = Path.Combine(dir, "game");
            string live = fixture(game, Slot, "A"), incoming = fixture(origin, Slot, "B");
            var settings = new LauncherSettings();
            settings.Saves.ActiveSlot = Slot;
            settings.Saves.BackupDir = Path.Combine(dir, "archive");
            LauncherSaves.QueueSlotSource(settings, "", origin);
            string user = Directory.GetParent(live)!.Parent!.Parent!.FullName;
            int writes = 0;
            var outcome = LauncherSaves.ApplyPendingSlotAsync(settings, "test/port", game, () =>
            {
                writes++;
                string stage = Directory.GetDirectories(user, "*.incoming-*").Single();
                File.WriteAllText(change switch
                {
                    "source" => incoming,
                    "target" => live,
                    _ => Path.Combine(stage, "v1", "0")
                }, "C");
                return true;
            }).GetAwaiter().GetResult();
            check(outcome?.FailureOperation == "SaveCopy" && writes == 1 &&
                File.ReadAllText(live) == (change == "target" ? "C" : "A") &&
                Directory.GetDirectories(user, "*.incoming-*").Length == 0, $"reject {change} modified during persistence");
        }
        foreach (int keep in new[] { 1, 10 })
        foreach (bool throws in new[] { false, true })
        {
            string repo = $"Test/Port-{keep}-{throws}";
            string dir = Path.Combine(work, repo);
            string origin = Path.Combine(dir, "origin"), game = Path.Combine(dir, "game");
            string current = fixture(game, Slot, "A");
            string source = fixture(origin, Slot, "B");
            var settings = new LauncherSettings();
            settings.Saves.ActiveSlots[repo] = Slot;
            settings.Saves.BackupDir = Path.Combine(dir, "archive");
            settings.Saves.KeepBackups = keep;
            settings.Saves.PendingSlotSources[repo] = origin; // 0.4.2 settings have no activation id.
            LauncherSettings? disk = null;
            int calls = 0;
            bool Persist()
            {
                // Match Normalize replacing dictionaries even when the following write fails.
                var saves = settings.Saves;
                saves.PendingSlotSources = new(saves.PendingSlotSources, StringComparer.OrdinalIgnoreCase);
                saves.PendingSlotActivations = new(saves.PendingSlotActivations, StringComparer.OrdinalIgnoreCase);
                if (++calls == 1)
                {
                    check(File.ReadAllText(current) == "A", "intent is persisted before replacing the runtime slot");
                    disk = new LauncherSettings();
                    disk.Saves.ActiveSlots[repo] = Slot;
                    disk.Saves.BackupDir = saves.BackupDir;
                    disk.Saves.KeepBackups = keep;
                    disk.Saves.PendingSlotSources[repo] = saves.PendingSlotSources[repo];
                    disk.Saves.PendingSlotActivations[repo] = saves.PendingSlotActivations[repo];
                    return true;
                }
                if (throws) throw new IOException("simulated write failure");
                return false;
            }
            var failed = LauncherSaves.ApplyPendingSlotAsync(settings, repo, game, Persist).GetAwaiter().GetResult();
            check(failed is { Ok: false, FailureOperation: "SavePersist" } && calls == 2 &&
                settings.Saves.PendingSlotSources[repo] == origin &&
                settings.Saves.PendingSlotActivations[repo] == disk!.Saves.PendingSlotActivations[repo] &&
                File.ReadAllText(current) == "B", "final settings failure preserves activation proof and pending state");
            string archive = Directory.GetFiles(settings.Saves.BackupDir, "*.zip").Single();
            File.WriteAllText(current, "C");
            File.Delete(source);
            var retry = throws ? settings : disk!;
            check(LauncherSaves.ApplyPendingSlotAsync(retry, repo, Path.Combine(dir, "other"), () => true).GetAwaiter().GetResult()
                is { FailureOperation: "SaveConflict" }, "never finalize a different runtime directory");
            var owner = Directory.GetParent(current)!.Parent!.Parent!;
            string user = owner.FullName;
            string other = user + "-other";
            Directory.Move(user, other);
            check(LauncherSaves.ApplyPendingSlotAsync(retry, repo, game, () => true).GetAwaiter().GetResult() is { FailureOperation: "SaveConflict" },
                "a different owner with the same slot cannot consume the completion proof");
            Directory.Move(other, user);
            var done = LauncherSaves.ApplyPendingSlotAsync(retry, repo, game, () => true).GetAwaiter().GetResult();
            check(done is { Ok: true } && !retry.Saves.PendingSlotSources.ContainsKey(repo) &&
                !retry.Saves.PendingSlotActivations.ContainsKey(repo) && File.ReadAllText(current) == "C",
                $"keep={keep} retry (reloaded={!throws}) preserves newer progress even when original source disappeared");
            check(Directory.GetFiles(settings.Saves.BackupDir, "*.zip").Single() == archive &&
                ReadArchive(archive) == "A", "pending retry preserves original backup bytes");
            check(LauncherSaves.ApplyPendingSlotAsync(retry, repo, game, () => throw new Exception()).GetAwaiter().GetResult() is null,
                "ordinary startup with no pending choice does not write");
            File.WriteAllText(source, "D");
            LauncherSaves.QueueSlotSource(retry, repo, origin);
            check(LauncherSaves.ApplyPendingSlotAsync(retry, repo, game, () => true).GetAwaiter().GetResult() is { Ok: true } &&
                File.ReadAllText(current) == "D", "explicitly reselecting the same slot is a new request");
        }

        // A sync client can change progress after validation, before the selection is applied.
        foreach (bool copy in new[] { true, false })
        {
            var changed = new LauncherSettings();
            string dir = Path.Combine(work, "changed-during-selection-" + copy);
            string local = Path.Combine(dir, "local");
            string source = copy ? Path.Combine(dir, "source") : local;
            string progress = fixture(source, Slot, "playable");
            string original = copy ? fixture(local, Slot, "original") : progress;
            changed.Saves.BackupDir = Path.Combine(dir, "history");
            changed.Saves.ActiveSlot = Slot;
            LauncherSaves.QueueSlotSource(changed, "", source);
            int writes = 0;
            var missing = LauncherSaves.ApplyPendingSlotAsync(changed, "Other/Port", local, () =>
            {
                if (++writes == 1)
                {
                    if (copy) File.WriteAllText(progress, "");
                    else File.Delete(progress);
                }
                return true;
            }).GetAwaiter().GetResult();
            check(missing is { Ok: false, FailureOperation: "SaveCopy" } && writes == 1 &&
                changed.Saves.PendingSlotSources.ContainsKey("") && (!copy || File.ReadAllText(original) == "original"),
                $"changed progress cannot mark a slot as activated or replace a good copy (copy={copy})");
        }

        var test = new LauncherSettings();
        const string key = ""; // Global selection, inherited by a repository with no override.
        string target = Path.Combine(work, "target"), from = Path.Combine(work, "from");
        string runtimeFile = fixture(target, Slot, "original");
        test.Saves.ActiveSlot = Slot;
        test.Saves.BackupDir = Path.Combine(work, "backup");
        SaveOperationResult? Apply(Func<bool> persist) => LauncherSaves.ApplyPendingSlotAsync(test, "Other/Port", target, persist).GetAwaiter().GetResult();
        LauncherSaves.QueueSlotSource(test, key, "../relative");
        foreach (string phase in new[] { "confirm", "cancel", "notice" })
        {
            var choice = new LauncherSettings();
            choice.Saves.ActiveSlot = Slot;
            LauncherSaves.QueueSlotSource(choice, key, "../relative");
            using var lifetime = new CancellationTokenSource();
            int prompts = 0, writes = 0, resumes = 0;
            try
            {
                LauncherVI.LaunchSavePreparation.PrepareAsync(choice, "Other/Port", new(), "game.exe",
                    () => { writes++; return true; }, () => true, _ => { },
                    _ => { if (phase == "notice" && writes == 1) LauncherSaves.QueueSlotSource(choice, key, from); },
                    _ => { }, _ => "conflict", (_, active) =>
                    {
                        prompts++;
                        if (phase == "confirm") LauncherSaves.QueueSlotSource(choice, key, from);
                        if (phase == "cancel") lifetime.Cancel();
                        return Task.FromResult(true);
                    }, _ => throw new Exception(), () => { resumes++; return Task.CompletedTask; },
                    lifetime.Token).GetAwaiter().GetResult();
                throw new Exception("stale handoff continued at " + phase);
            }
            catch (OperationCanceledException)
            {
                check(prompts == 1 && writes == (phase == "notice" ? 1 : 0) && resumes == 0 &&
                    choice.Saves.PendingSlotSources[key] == (phase == "cancel" ? "../relative" : from) &&
                    File.ReadAllText(runtimeFile) == "original", "launch stops on replacement at " + phase);
            }
        }
        bool notified = false, warned = false;
        bool proceed = LauncherVI.LaunchSavePreparation.PrepareAsync(test, "Other/Port", new(), "game.exe",
            () => throw new InvalidOperationException(), () => true, _ => { },
            line => warned |= line.Contains(nameof(IOException)), _ => throw new IOException(),
            error => error?.FailureOperation ?? "", (detail, current) =>
            {
                notified = detail == "SaveInvalid" && current();
                return Task.FromResult(false);
            }, _ => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            default).GetAwaiter().GetResult();
        check(!proceed && notified && warned, "failed diagnostics preserve conflict prompt and decline");
        foreach (bool cancel in new[] { true, false })
        {
            using var stop = new CancellationTokenSource();
            int profile = test.Saves.Profile;
            try
            {
                LauncherVI.LaunchSavePreparation.PrepareAsync(test, "Other/Port", new(), "game.exe",
                    () => true, () => true, _ => { }, _ => { }, _ => { if (cancel) stop.Cancel(); },
                    _ => { test.Saves.Profile++; return "stale"; }, (_, _) => throw new Exception("stale prompt"),
                    _ => throw new Exception("stale failure"), () => Task.CompletedTask, stop.Token).GetAwaiter().GetResult();
                throw new Exception("stale save request accepted");
            }
            catch (OperationCanceledException)
            {
                check(cancel == (test.Saves.Profile == profile), "save prompt rechecks cancellation and profile");
            }
            finally { test.Saves.Profile = profile; }
        }
        check(Apply(() => true)?.FailureOperation == "SaveInvalid", "reject relative save path");
        LauncherSaves.QueueSlotSource(test, key, from);
        check(Apply(() => true)?.FailureOperation == "SaveSourceMissing" &&
            test.Saves.PendingSlotActivations.Count == 0, "missing source can be retried without stale intent");
        fixture(from, Slot, "replacement");
        File.WriteAllText(test.Saves.BackupDir, "block");
        check(Apply(() => true)?.FailureOperation == "SaveBackup" && test.Saves.PendingSlotActivations.Count == 0,
            "backup failure does not start activation");
        File.Delete(test.Saves.BackupDir);
        check(Apply(() => false)?.FailureOperation == "SavePersist" && test.Saves.PendingSlotActivations.Count == 0 &&
            File.ReadAllText(runtimeFile) == "original", "intent write failure leaves original slot untouched");
        test.Saves.PendingSlotActivations[key] = Guid.NewGuid().ToString("N");
        var interrupted = Apply(() => true);
        check(interrupted?.FailureOperation == "SaveConflict" && interrupted?.DiagnosticReason == "interrupted-intent" &&
            File.ReadAllText(runtimeFile) == "original",
            "interrupted intent alone neither replays nor claims success and records diagnostic reason");
        var pending = LauncherSaves.PendingSelectionFor(test, "Other/Port");
        string replacement = Guid.NewGuid().ToString("N");
        test.Saves.PendingSlotActivations[key] = replacement;
        foreach (bool cancelledRequest in new[] { false, true })
        {
            var selection = cancelledRequest ? LauncherSaves.PendingSelectionFor(test, "Other/Port") : pending;
            bool wrote = false;
            try
            {
                LauncherSaves.SkipPendingSlot(test, "Other/Port", selection, () => wrote = true,
                    new CancellationToken(cancelledRequest));
                throw new InvalidOperationException("expired skip accepted");
            }
            catch (OperationCanceledException)
            {
                check(!wrote && test.Saves.PendingSlotActivations[key] == replacement,
                    $"expired skip preserves new intent, cancelled={cancelledRequest}");
            }
        }
        foreach (string path in new[] { "decline", "stale", "blocked", "persist-failed" })
        {
            bool active = true, wrote = false, resumed = false;
            var preparation = new LauncherVI.LaunchSavePreparation(false, path == "blocked"
                ? SaveOperationResult.Fail("", "WriteFailed") : interrupted);
            try
            {
                bool accepted = preparation.ContinueAsync(test, "Other/Port", () => { wrote = true; return false; },
                    () => active, (_, allow) =>
                    {
                        if (allow != (path != "blocked")) throw new InvalidOperationException("unexpected skip option");
                        active = path != "stale";
                        return Task.FromResult(path != "decline");
                    }, () => { resumed = true; return Task.CompletedTask; }, _ => { }, default).GetAwaiter().GetResult();
                check(path != "stale" && accepted == (path == "persist-failed") && resumed == accepted && wrote == accepted,
                    $"save failure decision {path}");
            }
            catch (OperationCanceledException) when (path == "stale")
            {
                check(!resumed && !wrote, "expired save prompt cannot persist or resume");
            }
            check(test.Saves.PendingSlotActivations[key] == replacement && File.ReadAllText(runtimeFile) == "original",
                $"save failure preserves original and intent {path}");
        }
        check(!LauncherSaves.ClearPendingSlot(test, "Other/Port", () => false) &&
            test.Saves.PendingSlotSources.ContainsKey(key) && test.Saves.PendingSlotActivations.ContainsKey(key),
            "ClearPendingSlot rolls back when settings persistence fails");
        check(LauncherSaves.ClearPendingSlot(test, "Other/Port", () => true) &&
            !test.Saves.PendingSlotSources.ContainsKey(key) && !test.Saves.PendingSlotActivations.ContainsKey(key) &&
            test.Saves.ActiveSlot == Slot && File.ReadAllText(runtimeFile) == "original" &&
            Apply(() => true) is null,
            "ClearPendingSlot clears stuck pending activation without deleting active slot or save files");
        LauncherSaves.QueueSlotSource(test, key, from);
        try
        {
            new LauncherVI.LaunchSavePreparation(false, interrupted).ContinueAsync(
                test, "Other/Port", () => true, () => true, (_, allow) => Task.FromResult(allow),
                () => { LauncherSaves.QueueSlotSource(test, key, from); return Task.CompletedTask; },
                _ => { }, default).GetAwaiter().GetResult();
            throw new InvalidOperationException("selection changed during resume accepted");
        }
        catch (OperationCanceledException)
        {
            check(test.Saves.PendingSlotSources[key] == from && File.ReadAllText(runtimeFile) == "original",
                "reselection during resume cancels stale launch and preserves new intent");
        }
        int commits = 0, restarts = 0;
        bool continued = new LauncherVI.LaunchSavePreparation(false, interrupted).ContinueAsync(
            test, "Other/Port", () => ++commits == 1, () => true,
            (_, allow) => Task.FromResult(allow), () => { restarts++; return Task.CompletedTask; },
            _ => { }, default).GetAwaiter().GetResult();
        check(continued && commits == 1 && restarts == 1 && !test.Saves.PendingSlotSources.ContainsKey(key)
            && File.ReadAllText(runtimeFile) == "original", "confirmed skip commits and resumes once without overwriting");
        LauncherSaves.QueueSlotSource(test, key, from);
        check(Apply(() => true) is { Ok: true } && File.ReadAllText(runtimeFile) == "replacement",
            "explicit reselection after interrupted intent permits activation");
        var provider = Directory.GetParent(runtimeFile)!.Parent!.Parent!.Parent!.Name;
        Directory.CreateDirectory(Path.Combine(from, provider, "another-user", Slot, "v1"));
        LauncherSaves.QueueSlotSource(test, key, from);
        var duplicateSource = Apply(() => throw new Exception());
        check(duplicateSource?.FailureOperation == "SaveConflict" &&
            duplicateSource?.DiagnosticReason is "source-duplicate-slot" or "source-incomplete-slot" &&
            test.Saves.PendingSlotActivations.Count == 0 && File.ReadAllText(runtimeFile) == "replacement",
            "an empty duplicate slot cannot win source selection");
        check(LauncherPortRegistry.KnownProcessNames.Contains("victory-amd", StringComparer.OrdinalIgnoreCase),
            "KnownProcessNames includes victory-amd");
        LauncherSaves.QueueSlotSource(test, key, target);
        check(Apply(() => true) is { Ok: true } && File.ReadAllText(runtimeFile) == "replacement",
            "selecting the existing runtime slot can still touch and finalize it");
        TestRuntimeRoute(work, check, fixture);
        TestSkippedActivation(work, check, fixture);
        TestSelection(work, check, fixture);
    }

    private static void TestRuntimeRoute(string work, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        const string repo = "Test/Suspect";
        string home = Path.Combine(work, "profile"), profile = LauncherSaves.ProfileSaves(home);
        string original = Path.Combine(work, "original");
        string runtime = Path.Combine(original, "7952987A", "saves");
        string file = fixture(runtime, Slot, "original");
        fixture(profile, Slot, "profile");
        foreach (string exe in new[] { "suspect-classic.exe", "victory-suspect.exe" })
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SUSPECTCLASSIC_DATA_DIR"] = original,
                ["SUSPECT_DATA_DIR"] = original,
                ["XDG_CACHE_HOME"] = original,
            };
            check(LauncherSaves.RouteProfile(env, home, LauncherVersionContract.PortEnvPrefix(exe)) &&
                env["SUSPECT_DATA_DIR"] == Path.Combine(home, "data") && env["XDG_CACHE_HOME"] == original &&
                LauncherSaves.ResolveRuntimeSavesDir(env, work) == profile,
                "Suspect profile routing updates the real contract key and agrees with the cloud baseline");
        }
        var settings = new LauncherSettings();
        LauncherSaves.TryMarkActiveSlot(settings, repo, profile, Slot, () => true);
        var result = LauncherVI.LaunchSavePreparation.ApplyAsync(settings, repo, new() { ["SUSPECT_DATA_DIR"] = original },
            "suspect-classic.exe", () => throw new InvalidOperationException(), _ => { }, () => true, CancellationToken.None).GetAwaiter().GetResult();
        check(result is { CanSkip: true, Failure.FailureOperation: "SaveConflict" } && File.ReadAllText(file) == "original" &&
            LauncherSaves.PendingSlotSourceFor(settings, repo) == profile, "launch refuses to overwrite a different runtime save");
        string slotDir = Directory.GetParent(file)!.Parent!.FullName;
        Directory.Move(slotDir, slotDir + ".gone");
        check(LauncherSaves.ApplyPendingSlotAsync(settings, repo, runtime, () => true, createOnly: true).GetAwaiter().GetResult() is { FailureOperation: "SaveConflict" }
            && !Directory.Exists(slotDir), "a tombstoned runtime slot is not a free destination");
        Directory.Move(slotDir + ".gone", slotDir);
        var other = Path.Combine(work, "new-profile");
        check(LauncherSaves.ApplyPendingSlotAsync(settings, repo, other, () => true, createOnly: true).GetAwaiter().GetResult() is { Ok: true } &&
            LauncherSaves.ListSlots(other).Single().Id == Slot && File.ReadAllText(file) == "original",
            "an empty runtime can receive the slot without replacing existing progress");
    }

    private static void TestSkippedActivation(string work, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        const string repo = "Owner/Skip";
        string dir = Path.Combine(work, "skip");
        string source = Path.Combine(dir, "source"), target = Path.Combine(dir, "target");
        var settings = new LauncherSettings();
        settings.Saves.Dir = source;
        settings.Saves.BackupDir = Path.Combine(dir, "backups");
        fixture(source, Slot, "replacement");
        string original = fixture(target, Slot, "original");
        string container = Directory.GetParent(original)!.Parent!.FullName;
        string incomplete = Path.Combine(Directory.CreateDirectory(Path.Combine(container, "v2")).FullName, "0");
        File.WriteAllText(incomplete, "");
        var files = Directory.GetFiles(target, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));
        bool Unchanged() => files.Count == Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length &&
            files.All(entry => File.Exists(entry.Key) &&
                (File.ReadAllText(entry.Key), File.GetLastWriteTimeUtc(entry.Key)) == entry.Value) &&
            !Directory.Exists(settings.Saves.BackupDir);

        LauncherSaves.TryMarkActiveSlot(settings, repo, source, Slot, () => true);
        var failed = LauncherSaves.ApplyPendingSlotAsync(settings, repo, target, () => true).GetAwaiter().GetResult();
        check(failed?.DiagnosticReason == "target-incomplete-slot" &&
            LauncherSaves.ClearPendingSlot(settings, repo, () => true) &&
            !LauncherSaves.TryMigrateLegacySlot(settings, repo, target, failed) && Unchanged(),
            "skipping a conflict ends this launch's save writes");
        var next = LauncherSaves.ApplyPendingSlotAsync(settings, repo, target, () => true).GetAwaiter().GetResult();
        check(next is null && !LauncherSaves.TryMigrateLegacySlot(settings, repo, target, next) && Unchanged(),
            "next launch keeps the older version and empty latest version byte-for-byte with timestamps");

        string rollback = container + $".rollback-{Guid.NewGuid():N}";
        Directory.Move(container, rollback);
        check(!LauncherSaves.TryMigrateLegacySlot(settings, repo, target, null) && Directory.Exists(rollback) &&
            !Directory.Exists(container), "a displaced slot is not a free legacy migration destination");
        string fresh = Path.Combine(dir, "fresh");
        check(!LauncherSaves.TryMigrateLegacySlot(settings, repo, fresh, failed) && !Directory.Exists(fresh),
            "a skipped request cannot fall through even when the runtime slot is genuinely missing");
        check(LauncherSaves.TryMigrateLegacySlot(settings, repo, fresh, null) &&
            File.ReadAllText(Path.Combine(fresh, Path.GetRelativePath(target, original))) == "replacement",
            "legacy settings can still populate a genuinely empty slot");
    }

    private static void TestSelection(string work, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        const string a = "Owner/A", b = "Owner/B", other = "SARC0020~f3ad35e1a05a7da0";
        string first = Path.Combine(work, "first"), second = Path.Combine(work, "second");
        string original = fixture(first, Slot, "first");
        string foreign = fixture(second, Slot, "second");
        var settings = new LauncherSettings();
        var saves = settings.Saves;
        bool Select(string repo, string root, string slot) =>
            LauncherSaves.TryMarkActiveSlot(settings, repo, root, slot, () => true);
        SaveOperationResult Delete(string root, Func<bool> save) =>
            LauncherSaves.DeleteSelectedSlot(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, "owner/a", first, root, Slot, save);
        Select(a, first, Slot);
        saves.PendingSlotActivations[a] = "intent";
        Select(b, second, other);
        saves.BackupDir = Path.Combine(first, "nested-backup");
        check(Delete(first, () => true).FailureOperation == "SaveBackup" && File.Exists(original) &&
            saves.PendingSlotActivations[a] == "intent", "deletion stops before detaching a save if backup overlaps the group");
        saves.BackupDir = Path.Combine(work, "delete-history");
        bool Fail()
        {
            saves.ActiveSlots = new(saves.ActiveSlots, StringComparer.OrdinalIgnoreCase);
            saves.PendingSlotSources = new(saves.PendingSlotSources, StringComparer.OrdinalIgnoreCase);
            saves.PendingSlotActivations = new(saves.PendingSlotActivations, StringComparer.OrdinalIgnoreCase);
            throw new IOException();
        }
        bool StillSelected() => saves.ActiveSlot == other && saves.ActiveSlots[a] == Slot &&
            saves.PendingSlotSources[a] == first && saves.PendingSlotActivations[a] == "intent";
        check(!LauncherSaves.TryMarkActiveSlot(settings, a, second, other, Fail) && StillSelected(),
            "failed selection restores the former slot, source and in-flight id");
        check(Delete(first, () => false).FailureOperation == "SavePersist" && StillSelected() && File.Exists(original) &&
            Delete(first, Fail).FailureOperation == "SavePersist" && StillSelected() && File.Exists(original),
            "failed deletion settings commit never deletes the slot or forgets a pending activation");
        string version = Path.GetDirectoryName(original)!;
        foreach (string name in new[] { "manifest", "1", "blobs" })
            File.WriteAllText(Path.Combine(version, name), name);
        bool persistedBeforeDelete = false;
        using (File.OpenRead(original))
        {
            check(!Delete(first, () => persistedBeforeDelete = true).Ok && !persistedBeforeDelete &&
                StillSelected() && Directory.GetFiles(version).Length == 4 && File.ReadAllText(original) == "first",
                "locked deletion preserves every file and the original pending activation");
        }
        using (LauncherRuntime.PortOperation.TryEnter())
            check(Delete(first, () => true).FailureOperation == "SaveBusy" && StillSelected() && File.Exists(original),
                "a concurrent port operation prevents deletion");
        string user = Directory.GetParent(version)!.Parent!.FullName;
        bool PersistWithRollback()
        {
            var staged = Directory.GetDirectories(user, Slot + ".rollback-*").Single();
            return persistedBeforeDelete = File.ReadAllText(Path.Combine(staged, "v1", "0")) == "first" &&
                !saves.PendingSlotSources.ContainsKey(a);
        }
        check(Delete(first, PersistWithRollback).Ok &&
            persistedBeforeDelete && !File.Exists(original) && !saves.PendingSlotActivations.ContainsKey(a) &&
            LauncherSaves.ActiveSlotFor(settings, a) == "" && LauncherSaves.ActiveSlotFor(settings, b) == other &&
            saves.ActiveSlot == other && saves.PendingSlotSources[b] == second,
            "deleting A/X preserves B/Y and prevents A from inheriting Y");
        check(Directory.EnumerateFiles(saves.BackupDir, "*-before-delete.zip")
            .Any(file => LauncherSaves.InspectBackup(file).SlotCount == 1), "deleting a slot retains a readable group checkpoint");
        fixture(first, Slot, "new");
        Select(a, first, Slot);
        Select(b, second, Slot);
        Select("", second, Slot);
        check(Delete(first, () => true).Ok && File.Exists(foreign) && LauncherSaves.ActiveSlotFor(settings, a) == "" &&
            saves.ActiveSlots[b] == Slot && saves.PendingSlotSources[b] == second &&
            LauncherSaves.PendingSlotSourceFor(settings, "Other/Port") == second &&
            LauncherSaves.ApplyPendingSlotAsync(settings, a, first, () => true).GetAwaiter().GetResult() is null,
            "same-id selections from another root survive, including global requests, without reviving the deleted slot");
        fixture(first, Slot, "new");
        Select(a, second, Slot);
        check(Delete(first, () => false).Ok && saves.PendingSlotSources[a] == second,
            "deleting unrelated same-id progress needs no settings write");
        check(Delete(second, () => true).Ok && saves.ActiveSlot == "" && saves.PendingSlotSources.Count == 0 &&
            !File.Exists(foreign), "deleting the shared source clears the bound global and per-repository requests");
    }

    private static string ReadArchive(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var input = new StreamReader(zip.Entries.Single(e => e.FullName.EndsWith("/0")).Open());
        return input.ReadToEnd();
    }
}
