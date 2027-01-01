using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class ModRollbackChecks
{
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static void Run(string testRoot)
    {
        CheckSnapshotGuardAsync(testRoot).GetAwaiter().GetResult();
        var registry = LauncherWorkshopRegistry.Default();
        var original = registry.Load();
        string dir = Directory.CreateDirectory(Path.Combine(testRoot, "rollback")).FullName;
        string dll = Path.Combine(dir, "mod.dll");
        string ini = Path.Combine(dir, "settings.ini");
        string old = Path.Combine(dir, "old.dat");
        string added = Path.Combine(dir, "added.dat");
        WorkshopInstalledRecord Install(string version, string extra)
        {
            File.WriteAllText(dll, version);
            File.WriteAllText(ini, "default");
            File.WriteAllText(extra, version);
            var record = new WorkshopInstalledRecord
            {
                Id = "test.rollback", Kind = "mod", Version = version, InstalledPath = dir,
                TargetRepo = "example/test", Files = ["mod.dll", "settings.ini", Path.GetFileName(extra)],
            };
            foreach (string rel in record.Files)
                record.FileHashes.Add(rel, LauncherWorkshopStore.ComputeFileSha256(Path.Combine(dir, rel)));
            registry.Save([record]);
            return record;
        }

        try
        {
            var previous = Install("1", old);
            Require(LauncherModRollback.CaptureBeforeUpdate(previous, "2"), "capture failed");
            File.Delete(old);
            var current = Install("2", added);
            File.WriteAllText(ini, "edited");
            var snapshot = LauncherModRollback.FindSnapshot(current) ?? throw new Exception("missing snapshot");
            string backup = LauncherModRollback.SnapshotDirFor(snapshot.Key);
            string saved = Path.Combine(backup, "files", "mod.dll");
            string metadata = Path.Combine(backup, "snapshot.json");
            string json = File.ReadAllText(metadata);
            Task<IDisposable> Acquire(string repo, CancellationToken token)
            {
                Require(repo == current.TargetRepo, "wrong repo lock");
                return Task.FromResult<IDisposable>(new MemoryStream());
            }
            ModRollbackResult Restore() => LauncherModRollback.RollbackAsync(current, Acquire,
                LauncherWorkshopStore.SkipModVersion).GetAwaiter().GetResult();
            Require(!LauncherModRollback.RollbackAsync(current, (_, _) => throw new IOException("locked"),
                (_, _) => throw new Exception()).GetAwaiter().GetResult().Ok && File.Exists(metadata),
                "failed lock must preserve the backup");
            using var cancel = new CancellationTokenSource();
            var waiting = LauncherModRollback.RollbackAsync(current, async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new Exception();
            }, (_, _) => throw new Exception(), cancel.Token);
            cancel.Cancel();
            try { waiting.GetAwaiter().GetResult(); throw new Exception("cancel ignored"); }
            catch (OperationCanceledException) { Require(File.Exists(metadata), "cancel consumed snapshot"); }
            void Reject(string reason)
            {
                Require(!Restore().Ok, reason);
                Require(File.ReadAllText(dll) == "2" && File.ReadAllText(added) == "2" &&
                    File.ReadAllText(ini) == "edited" && registry.Load().Single().Version == "2" &&
                    File.Exists(metadata), $"destructive failure: {reason}");
            }
            snapshot.Key = "../other";
            File.WriteAllText(metadata, JsonSerializer.Serialize(snapshot));
            Reject("foreign snapshot key accepted");
            File.WriteAllText(metadata, json);
            File.Delete(saved);
            Reject("missing backup accepted");
            File.WriteAllText(saved, "corrupt");
            Reject("corrupt backup accepted");
            File.WriteAllText(saved, "1");
            File.WriteAllText(old, "unowned");
            Reject("unowned destination overwritten");
            File.Delete(old);
            current.InstalledAt = "stale";
            Reject("stale ledger accepted");
            current.InstalledAt = "";
            // Force a failure after other files have been staged. The ledger and all new files must survive.
            using (File.Open(added, FileMode.Open, FileAccess.Read, FileShare.Read)) Reject("locked file replaced");
            File.Move(dll, dll + LauncherWorkshopStore.DisabledSuffix);
            current.Enabled = false;
            current.DisabledFiles = ["mod.dll" + LauncherWorkshopStore.DisabledSuffix];
            registry.Save([current]);
            var result = Restore();
            var restored = registry.Load().Single();
            Require(result.Ok && !restored.Enabled && restored.Version == "1" &&
                File.ReadAllText(dll + LauncherWorkshopStore.DisabledSuffix) == "1" &&
                File.ReadAllText(ini) == "edited" && File.ReadAllText(old) == "1" && !File.Exists(added) &&
                !Directory.Exists(backup) && LauncherRuntime.Settings.Updates.SkippedModVersions[current.Id] == "2",
                "rollback did not preserve settings, enablement, version or skip: " + result.Message);
        }
        finally
        {
            registry.Save(original);
            LauncherRuntime.Settings.Updates.SkippedModVersions.Clear();
        }
    }

    private static async Task CheckSnapshotGuardAsync(string testRoot)
    {
        string dir = Directory.CreateDirectory(Path.Combine(testRoot, "snapshot-guard")).FullName;
        var build = new ModTargetBuild("example/guard", "1", "main", dir);
        string ledger = Path.Combine(testRoot, "snapshot-guard.json");
        string dll = Path.Combine(dir, "mods", "guard.dll");
        var registry = new LauncherWorkshopRegistry(ledger);
        byte[] bytes = [];
        using var http = new HttpClient(new MockZipHandler(() => bytes));
        WorkshopItem Package(string version)
        {
            using var stream = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry("mods/guard.dll").Open()))
                writer.Write(version);
            bytes = stream.ToArray();
            return LauncherWorkshopCatalogParser.ParseExtensionsJson("""
                {"items":[{"kind":"mod","id":"guard","version":"1","package":{"url":"workshop/mods/guard.zip"}}]}
                """).Items.Single() with
            {
                Version = version, SizeBytes = bytes.Length,
                PackageSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()
            };
        }

        Task<ModBatchOperationResult> Apply(WorkshopItem item, WorkshopModUpdate? update = null) =>
            LauncherWorkshopStore.SyncModAcrossReposAsync(item, [build], [], null, default, registry, http, _ => null,
                "en", update);
        var first = await Apply(Package("1"));
        Require(first.Ok && first.Details.Single().Deployment?.Snapshot == ModSnapshotState.NotRequested,
            "initial installation required a rollback point: " + first.Summary);
        var previous = registry.Load().Single();
        var next = Package("2");
        var update = new WorkshopModUpdate(next, previous, build);
        var capture = LauncherWorkshopStore.CaptureRollbackSnapshot;
        byte[] original = File.ReadAllBytes(ledger);
        void Unchanged(ModBatchOperationResult result)
        {
            Require(!result.Ok && result.InstalledCount == 0 && result.FailedCount == 1 &&
                result.Details.Single().Deployment is { Stage: ModDeploymentStage.Validation,
                    Snapshot: ModSnapshotState.Unavailable } && result.Summary.Contains("No rollback") &&
                File.ReadAllText(dll) == "1" && File.ReadAllBytes(ledger).SequenceEqual(original),
                "unconfirmed update changed the target or lost the warning: " + result.Summary);
        }

        try
        {
            string slot = LauncherModRollback.SnapshotDirFor(
                LauncherModRollback.ComputeKey(previous.Id, previous.TargetRepo, previous.InstalledPath));
            Directory.CreateDirectory(LauncherModRollback.RootDir);
            File.WriteAllText(slot, "occupied");
            Unchanged(await Apply(next, update));
            Require(File.ReadAllText(slot) == "occupied", "snapshot destination overwritten");
            File.Delete(slot);

            LauncherWorkshopStore.CaptureRollbackSnapshot = (current, incoming) =>
            {
                var pending = capture(current, incoming);
                string stage = Directory.EnumerateDirectories(LauncherModRollback.RootDir,
                    Path.GetFileName(slot) + ".tmp-*").Single();
                File.Delete(Path.Combine(stage, "files", "mods", "guard.dll"));
                return pending;
            };
            Unchanged(await Apply(next, update));
            Require(!Directory.Exists(slot), "incomplete snapshot published");
            LauncherWorkshopStore.CaptureRollbackSnapshot = (_, _) => throw new IOException("capture failed");
            Unchanged(await Apply(next, update));
            LauncherWorkshopStore.CaptureRollbackSnapshot = (_, _) => null;
            Unchanged(await Apply(next));
            var blocked = await Apply(next, update);
            Unchanged(blocked);
            int retries = 0;
            Task<ModBatchOperationResult> Retry(bool accept, CancellationTokenSource? stop = null) =>
                LauncherWorkshopStore.RetryBlockedModUpdatesAsync(blocked, next, [build], [previous], "en",
                    stop?.Token ?? default, (selection, warning) =>
                    {
                        Require(!Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate) && selection == update &&
                            warning.Contains("No rollback"), "wrong confirmation scope");
                        stop?.Cancel();
                        return Task.FromResult(accept);
                    }, approved =>
                    {
                        retries++;
                        return Apply(next, approved);
                    });
            Unchanged(await Retry(false));
            using var stop = new CancellationTokenSource();
            try { await Retry(true, stop); throw new Exception("cancelled consent accepted"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Require(retries == 0, "declined update retried");

            var changed = registry.Load().Single();
            changed.InstallId = Guid.NewGuid().ToString("N");
            registry.Save([changed]);
            Require(!(await Retry(true)).Ok && File.ReadAllText(dll) == "1", "consent followed another installation");
            registry.Save([previous]);
            var other = new ModRepoOperationDetail("example/other", testRoot, true, "install", "done");
            var mixed = blocked with { InstalledCount = 1, Details = [other, .. blocked.Details] };
            var allowed = await LauncherWorkshopStore.RetryBlockedModUpdatesAsync(mixed, next,
                [build, new(other.Repo, "1", "other", testRoot)], [previous], "en", default,
                (_, _) => Task.FromResult(true), approved =>
                {
                    retries++;
                    Require(approved.Build == build, "retried a completed target");
                    return Apply(next, approved);
                });
            Require(allowed.Ok && retries == 2 && allowed.InstalledCount == 2 && allowed.FailedCount == 0 &&
                allowed.Details[0] == other && allowed.Details[1].Deployment is { Stage: ModDeploymentStage.Registered,
                    Snapshot: ModSnapshotState.Unavailable } && allowed.Summary.Contains("No rollback") &&
                File.ReadAllText(dll) == "2" && registry.Load().Single().Version == "2",
                "confirmed update failed or hid missing snapshot: " + allowed.Summary);

            var old = new WorkshopInstalledRecord
            {
                Kind = "mod", Id = "PandaMart", Version = "8", TargetRepo = "skuza-oss/vodka",
                Sha256 = LauncherWorkshopCatalogParser.PandaMartV8Hash, InstalledPath = dir,
                Files = ["mods/plugins/phonemod.asi"]
            };
            var panda = next with { Id = old.Id, Version = old.Version, TargetRepos = [old.TargetRepo],
                PackageMode = "mod-package", PackageSha256 = old.Sha256,
                InstallLayout = LauncherWorkshopCatalogParser.LayoutVisePlugins };
            var fix = new WorkshopModUpdate(panda, old, new(old.TargetRepo, "", "", dir));
            var migrated = new WorkshopInstalledRecord { Id = old.Id, Kind = "mod", Version = old.Version,
                Sha256 = old.Sha256, TargetRepo = old.TargetRepo, InstalledPath = dir, InstallLayout = panda.InstallLayout };
            Require(LauncherWorkshopStore.IsPandaMartLayoutFix(old, panda) &&
                LauncherWorkshopStore.GuardModSnapshot(old, migrated, fix, null, "en")?.Message.Contains("layout") == true,
                "same-version migration bypassed snapshot protection");
            var confirmed = await fix.ConfirmWithoutSnapshotAsync(_ => Task.FromResult(true), default);
            Require(LauncherWorkshopStore.GuardModSnapshot(old, migrated, confirmed, null, "en") == null,
                "confirmed layout migration rejected");
            Require(LauncherWorkshopStore.GuardModSnapshot(old, migrated, confirmed, null, "en") != null,
                "reused consent for a second attempt");
            confirmed = await fix.ConfirmWithoutSnapshotAsync(_ => Task.FromResult(true), default);
            migrated.Sha256 = new string('0', 64);
            Require(LauncherWorkshopStore.GuardModSnapshot(old, migrated, confirmed, null, "en") != null,
                "layout consent followed a different package");
        }
        finally { LauncherWorkshopStore.CaptureRollbackSnapshot = capture; }
    }

    internal static async Task ScheduleAsync()
    {
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"kind":"mod","id":"sample","version":"1","package":{"url":"workshop/mods/sample.zip"}}]}
            """).Items.Single();
        var build = new ModTargetBuild("example/test", "1", "id", "dir");
        WorkshopModUpdate Update(string id, params string[] prerequisites) =>
            new(item with { Id = id, Dependencies = prerequisites }, new WorkshopInstalledRecord(), build);
        var source = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var task = LauncherWorkshopStore.RunModUpdatesAsync(
            [Update("a"), Update("b", "a"), Update("c", "b"), Update("d"), Update("e", "f"), Update("f", "e")],
            "dependency", (entry, _) =>
            {
                calls.Add(entry.Item.Id);
                return entry.Item.Id == "a" ? source.Task : Task.FromResult((true, ""));
            }, default);
        Require(calls.SequenceEqual(["a", "d"]), "dependent launched before its prerequisite finished");
        source.SetResult((false, "failed"));
        var results = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(calls.SequenceEqual(["a", "d"]) && results.Count == 6 &&
            results.Count(r => r.Message == "dependency") == 4, "cycle or transitive failure was not isolated");
        using var stop = new CancellationTokenSource();
        calls.Clear();
        var cancelled = await LauncherWorkshopStore.RunModUpdatesAsync([Update("a"), Update("b")],
            "dependency", (entry, _) =>
            {
                calls.Add(entry.Item.Id);
                stop.Cancel();
                return Task.FromCanceled<(bool, string)>(stop.Token);
            }, stop.Token);
        Require(cancelled.Count == 0 && calls.SequenceEqual(["a"]), "queued update escaped cancellation");
    }
}
