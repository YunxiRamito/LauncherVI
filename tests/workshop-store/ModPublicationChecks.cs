using System.IO.Compression;
using System.Security.Cryptography;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class ModPublicationChecks
{
    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    internal static async Task RunAsync(string testRoot)
    {
        string root = Directory.CreateDirectory(Path.Combine(testRoot, "publication")).FullName;
        string exe = Path.Combine(root, "game.exe");
        File.WriteAllText(exe, "game");
        var build = LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "demo/publication", Version = "1", BuildId = "desktop",
            Directory = root, FileName = "game.exe", SizeBytes = 4
        });
        var target = new ModTargetBuild(build.Repo, build.Version, build.BuildId, root, build.FileName);
        var registryPath = Path.Combine(root, "ledger.json");
        var registry = new LauncherWorkshopRegistry(registryPath);
        string staging = Path.Combine(LauncherPaths.CacheDir, "workshop-staging");
        string payload = Path.Combine(root, "mods", "publish.dll");
        var operations = LauncherRuntime.PortOperation;
        var originalLock = LauncherWorkshopStore.AcquireRepoWriteLock;
        var capture = LauncherWorkshopStore.CaptureRollbackSnapshot;
        bool held = false;
        int acquired = 0, requests = 0;
        Action? beforeGrant = null;
        byte[] bytes = [];
        using var http = new HttpClient(new MockZipHandler(() =>
        {
            Require(operations.IsBusy && !held && !Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate), "download inside write lock");
            requests++;
            return bytes;
        }));
        WorkshopItem Package(string version)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            {
                using (var entry = zip.CreateEntry("mods/publish.dll").Open())
                    entry.Write(System.Text.Encoding.UTF8.GetBytes(version));
                if (version == "3") zip.CreateEntry("mods/late.dat");
            }
            bytes = stream.ToArray();
            return LauncherWorkshopCatalogParser.ParseExtensionsJson("""
                {"items":[{"kind":"mod","id":"publish","version":"1","package":{"url":"workshop/mods/publish.zip"}}]}
                """).Items.Single() with
            {
                Version = version, SizeBytes = bytes.Length,
                PackageSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
            };
        }

        Task<ModBatchOperationResult> Update(WorkshopItem item, CancellationToken token = default) =>
            LauncherWorkshopStore.SyncModAcrossReposAsync(item, [target], [], null, token, registry, http, _ => null,
                "en", new(item, registry.Load().Single(), target));
        try
        {
            LauncherWorkshopStore.AcquireRepoWriteLock = (repo, _) =>
            {
                Require(operations.IsBusy && repo == target.Repo && !held && !Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate),
                    "wrong lock order or nested lease");
                acquired++;
                held = true;
                beforeGrant?.Invoke();
                return Task.FromResult<IDisposable>(new Lease(() =>
                {
                    Require(operations.IsBusy && !Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate), "incorrect release order");
                    held = false;
                }));
            };
            var first = await LauncherWorkshopStore.InstallOrUpdateExtensionAsync(Package("1"), target.Repo,
                null, default, registry, httpClientOverride: http, runningProcessChecker: _ => null);
            Require(first.Ok && first.Deployment?.Stage == ModDeploymentStage.Registered && acquired == 1 &&
                !held && requests == 1 && File.ReadAllText(payload) == "1", "direct install: " + first.Message);

            var next = Package("2");
            LauncherWorkshopStore.CaptureRollbackSnapshot = (previous, current) =>
            {
                Require(held && Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate), "capture outside locks");
                return capture(previous, current);
            };
            beforeGrant = () => File.Delete(exe);
            var stale = await Update(next);
            Require(!stale.Ok && stale.Details.Single().Deployment?.Stage == ModDeploymentStage.Validation &&
                !held && File.ReadAllText(payload) == "1", "stale build published");
            File.WriteAllText(exe, "game");
            using var stop = new CancellationTokenSource();
            beforeGrant = stop.Cancel;
            try { await Update(next, stop.Token); throw new Exception("cancelled publication proceeded"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Require(!held && File.ReadAllText(payload) == "1", "cancelled publication changed files or leaked lock");

            beforeGrant = null;
            var second = await Update(next);
            var prior = registry.Load().Single();
            Require(second.Ok && second.Details.Single().Deployment?.Snapshot == ModSnapshotState.Available &&
                LauncherModRollback.FindSnapshot(prior)?.PreviousVersion == "1", "missing snapshot: " + second.Summary);

            var third = Package("3");
            byte[] ledger = File.ReadAllBytes(registryPath);
            string late = Path.Combine(root, "mods", "late.dat");
            LauncherWorkshopStore.CaptureRollbackSnapshot = (previous, current) =>
            {
                File.WriteAllText(late, "foreign");
                return capture(previous, current);
            };
            var conflict = await Update(third);
            Require(!conflict.Ok && conflict.Details.Single().Deployment is
                { Stage: ModDeploymentStage.Publishing, Compensation: ModCompensation.Restored } &&
                File.ReadAllText(late) == "foreign" && File.ReadAllText(payload) == "2" &&
                File.ReadAllBytes(registryPath).SequenceEqual(ledger), "late conflict overwrote foreign data");
            File.Delete(late);
            LauncherWorkshopStore.CaptureRollbackSnapshot = capture;
            using (File.Open(registryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var blocked = await Update(third);
                Require(!blocked.Ok && blocked.Details.Single().Deployment is
                    { Stage: ModDeploymentStage.Registration, Compensation: ModCompensation.Restored },
                    "did not report registration failure: " + blocked.Summary);
            }
            Require(!held && File.ReadAllText(payload) == "2" && File.ReadAllBytes(registryPath).SequenceEqual(ledger) &&
                LauncherModRollback.FindSnapshot(prior)?.PreviousVersion == "1", "compensation lost files or old snapshot");

            LauncherWorkshopStore.CaptureRollbackSnapshot = (_, _) => null;
            var unavailable = await Update(third);
            Require(unavailable.Ok && unavailable.Details.Single().Deployment is
                { Stage: ModDeploymentStage.Registered, Snapshot: ModSnapshotState.Unavailable } &&
                unavailable.Summary.Contains("No rollback") && LauncherModRollback.FindSnapshot(registry.Load().Single()) == null,
                "silent snapshot loss: " + unavailable.Summary);

            int beforeRepair = acquired;
            File.Delete(payload);
            WorkshopOperationResult repair;
            using (var outer = operations.TryEnter())
            {
                Require(outer != null, "update leaked a lease");
                repair = await LauncherWorkshopStore.RepairModRecordAsync(registry.Load().Single(), [third],
                    registry: registry, httpClientOverride: http, runningProcessChecker: _ => null);
            }
            Require(repair.Ok && repair.Deployment?.Stage == ModDeploymentStage.Registered &&
                acquired == beforeRepair + 1 && File.ReadAllText(payload) == "3", "repair: " + repair.Message);

            string local = Path.Combine(testRoot, "private.dll");
            File.WriteAllText(local, "approved");
            int beforeBusy = acquired;
            using (var outer = operations.TryEnter())
            {
                Require(outer != null, "repair leaked a lease");
                var current = registry.Load().Single();
                Require(!LauncherWorkshopStore.ImportLocalModToRepos(local, [target], registry: registry).Ok &&
                    !LauncherWorkshopStore.ChangeMods([current], false, [], registry, _ => null).Ok &&
                    !(await LauncherWorkshopStore.SyncModAcrossReposAsync(third, [target], [], null, default,
                        registry, http, _ => null)).Ok && acquired == beforeBusy, "exclusive lease bypassed");
                var removal = await LauncherWorkshopStore.SyncModUnderOperationAsync(third, [], [current], null,
                    default, registry, http, _ => null);
                Require(removal.Ok && acquired == beforeBusy + 1 && !held && operations.IsBusy &&
                    !File.Exists(payload), "nested removal reacquired a lease: " + removal.Summary);
            }
            beforeGrant = () => File.WriteAllText(local, "changed");
            var imported = LauncherWorkshopStore.ImportLocalModToRepos(local, [target], registry: registry,
                runningProcessChecker: _ => null);
            Require(imported.Ok && !held && File.ReadAllText(local) == "changed" &&
                File.ReadAllText(Path.Combine(root, "mods", "private.dll")) == "approved", "local source reread");
            beforeGrant = null;
            var importedRecord = registry.Load().Single();
            Require(LauncherWorkshopStore.ChangeMods([importedRecord], false, [], registry, _ => null).Ok &&
                !held && !operations.IsBusy, "standalone change did not own and release its leases");
            Require(!Directory.EnumerateFileSystemEntries(staging).Any() &&
                !Directory.EnumerateDirectories(LauncherModRollback.RootDir, "*.tmp-*").Any(), "orphaned stage");
        }
        finally
        {
            LauncherWorkshopStore.AcquireRepoWriteLock = originalLock;
            LauncherWorkshopStore.CaptureRollbackSnapshot = capture;
        }
    }

    internal static void ChangeOrder(string testRoot)
    {
        var original = LauncherWorkshopStore.AcquireRepoWriteLock;
        var operations = LauncherRuntime.PortOperation;
        var order = new List<string>();
        try
        {
            LauncherWorkshopStore.AcquireRepoWriteLock = (key, _) =>
            {
                Require(operations.IsBusy && !Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate), "write before operation");
                order.Add("+" + key);
                if (key == "z") throw new IOException("busy");
                return Task.FromResult<IDisposable>(new Lease(() =>
                {
                    Require(operations.IsBusy, "released operation too early");
                    order.Add("-" + key);
                }));
            };
            var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "multi.json"));
            var selection = new[] { " Z", "b", "a", "B " }.Select(repo => new WorkshopInstalledRecord
                { Kind = "mod", TargetRepo = repo }).ToList();
            var result = LauncherWorkshopStore.ChangeMods(selection, false, [], registry, _ => null);
            Require(!result.Ok && order.SequenceEqual(["+a", "+b", "+z", "-b", "-a"]) &&
                !operations.IsBusy, "multi-repo lock order: " + string.Join(",", order));

            using var blocked = new SemaphoreSlim(0, 1);
            LauncherWorkshopStore.AcquireRepoWriteLock = async (_, token) =>
            {
                Require(token.CanBeCanceled && operations.IsBusy, "non-cancellable synchronous lock");
                await blocked.WaitAsync(token).ConfigureAwait(false);
                return new Lease(() => blocked.Release());
            };
            var busy = LauncherWorkshopStore.ChangeMods(selection, false, [], registry, _ => null, "en");
            Require(!busy.Ok && busy.Message.Contains("Try again later") && !operations.IsBusy,
                "contended change did not fail fast");
        }
        finally { LauncherWorkshopStore.AcquireRepoWriteLock = original; }
    }

    internal static void Layout(string testRoot)
    {
        string root = Directory.CreateDirectory(Path.Combine(testRoot, "layout-rollback")).FullName;
        var registry = LauncherWorkshopRegistry.Default();
        var original = registry.Load();
        string At(string path) => Path.Combine(root, path);
        WorkshopInstalledRecord Install(string layout, string prefix)
        {
            Directory.CreateDirectory(At(prefix));
            var record = new WorkshopInstalledRecord
            {
                Id = "PandaMart", Kind = "mod", Version = "8", TargetRepo = "skuza-oss/vodka",
                InstallLayout = layout, InstalledPath = root, Sha256 = LauncherWorkshopCatalogParser.PandaMartV8Hash,
                InstallId = Guid.NewGuid().ToString("N"), InstalledAt = DateTime.UtcNow.ToString("O"),
                Files = [prefix + "/phonemod.asi", prefix + "/pandamart.ini"],
                PlayerConfigs = [prefix + "/pandamart.ini"]
            };
            foreach (string file in record.Files)
            {
                File.WriteAllText(At(file), file.EndsWith(".ini") ? "custom" : "plugin");
                record.FileHashes[file] = LauncherWorkshopStore.ComputeFileSha256(At(file));
            }
            return record;
        }
        try
        {
            var old = Install("mods-dir", "mods/plugins");
            var next = Install("vise-plugins", "bin/vise/plugins");
            next.InstallLayout = "proxy-root";
            Require(LauncherModRollback.CaptureBeforeUpdate(old, next) == null, "unapproved layout accepted");
            next.InstallLayout = "vise-plugins";
            using var pending = LauncherModRollback.CaptureBeforeUpdate(old, next);
            Require(pending != null && LauncherModRollback.FindSnapshot(next) == null, "snapshot exposed before commit");
            File.Delete(At(old.Files[0]));
            registry.Save([next]);
            Require(pending!.Publish(), "could not publish layout snapshot");
            next.Sha256 = new string('0', 64);
            Require(LauncherModRollback.FindSnapshot(next) == null, "unrelated same-version package accepted");
            next.Sha256 = LauncherWorkshopCatalogParser.PandaMartV8Hash;
            File.WriteAllText(At(next.Files[1]), "new edit");
            var result = LauncherModRollback.RollbackAsync(next).GetAwaiter().GetResult();
            Require(result.Ok && registry.Load().Single().InstallLayout == "mods-dir" &&
                File.Exists(At(old.Files[0])) && !File.Exists(At(next.Files[0])) &&
                File.ReadAllText(At(old.Files[1])) == "custom" && File.ReadAllText(At(next.Files[1])) == "new edit",
                "same-version layout restore: " + result.Message);
        }
        finally
        {
            registry.Save(original);
            LauncherRuntime.Settings.Updates.SkippedModVersions.Remove("PandaMart");
        }
    }
}
