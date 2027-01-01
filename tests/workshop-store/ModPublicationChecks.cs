using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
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
            var paused = await Update(third);
            Require(!paused.Ok && paused.Details.Single().Deployment is
                { Stage: ModDeploymentStage.Validation, Snapshot: ModSnapshotState.Unavailable } &&
                !held && File.ReadAllText(payload) == "2" && File.ReadAllBytes(registryPath).SequenceEqual(ledger),
                "unconfirmed update published without a snapshot");
            var approved = await new WorkshopModUpdate(third, registry.Load().Single(), target)
                .ConfirmWithoutSnapshotAsync(_ => Task.FromResult(true), default);
            var unavailable = await LauncherWorkshopStore.SyncModAcrossReposAsync(third, [target], [], null, default,
                registry, http, _ => null, "en", approved);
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
            LauncherWorkshopStore.CaptureRollbackSnapshot = capture;
            await OwnershipAndRecovery(testRoot, target);
            await InstalledPackConfigurationAsync(target);
            LocalImportBatch(testRoot);
        }
        finally
        {
            LauncherWorkshopStore.AcquireRepoWriteLock = originalLock;
            LauncherWorkshopStore.CaptureRollbackSnapshot = capture;
        }
    }

    private static void LocalImportBatch(string testRoot)
    {
        ModTargetBuild Target(string repo, string version)
        {
            string directory = Directory.CreateDirectory(Path.Combine(testRoot, repo, version)).FullName;
            File.WriteAllText(Path.Combine(directory, "game.exe"), "game");
            LauncherInstalledBuilds.Record(new InstalledBuild
            {
                Repo = repo, Version = version, BuildId = "desktop",
                Directory = directory, FileName = "game.exe", SizeBytes = 4
            });
            return new(repo, version, "desktop", directory, "game.exe");
        }

        var first = Target("batch-z", "1");
        var other = Target("batch-a", "1");
        var last = Target("batch-z", "2");
        var targets = new[] { first, other, last };
        var registry = new LauncherWorkshopRegistry(Path.Combine(testRoot, "batch-import.json"));
        string source = Path.Combine(testRoot, "batch.dll");
        File.WriteAllText(source, "payload");
        string staleExe = Path.Combine(last.Directory, last.FileName);
        string Payload(ModTargetBuild t) => Path.Combine(t.Directory, "mods", "batch.dll");
        var order = new List<string>();
        bool fail = true, invalidate = false;
        LauncherWorkshopStore.AcquireRepoWriteLock = (key, _) =>
        {
            Require(LauncherRuntime.PortOperation.IsBusy && !Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate),
                "import acquired repository inside registry gate or before operation");
            Require(!order.Contains("+" + key), "recursive import lease");
            order.Add("+" + key);
            if (key == "batch-z")
            {
                if (fail) throw new IOException("second lease denied");
                if (invalidate) File.Delete(staleExe);
            }
            return Task.FromResult<IDisposable>(new Lease(() =>
            {
                Require(LauncherRuntime.PortOperation.IsBusy && !Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate),
                    "wrong import release order");
                order.Add("-" + key);
            }));
        };
        ModBatchOperationResult Import() => LauncherWorkshopStore.ImportLocalModToRepos(source, targets,
            registry: registry, runningProcessChecker: _ => null);
        Require(!Import().Ok && order.SequenceEqual(["+batch-a", "+batch-z", "-batch-a"]) &&
            !LauncherRuntime.PortOperation.IsBusy, "failed acquisition leaked the first import lease");
        order.Clear();
        fail = false;
        invalidate = true;
        Require(!Import().Ok && targets.All(t => !File.Exists(Payload(t))) && registry.Load().Count == 0 &&
            order.SequenceEqual(["+batch-a", "+batch-z", "-batch-z", "-batch-a"]) &&
            !LauncherRuntime.PortOperation.IsBusy, "stale last target allowed a partial local import");
        order.Clear();
        invalidate = false;
        File.WriteAllText(staleExe, "game");
        var result = Import();
        Require(result.Ok && result.InstalledCount == targets.Length && targets.All(t => File.Exists(Payload(t))) &&
            order.SequenceEqual(["+batch-a", "+batch-z", "-batch-z", "-batch-a"]) &&
            !LauncherRuntime.PortOperation.IsBusy, "batch import did not reuse ordered leases: " + result.Summary);
    }

    private static async Task OwnershipAndRecovery(string testRoot, ModTargetBuild target)
    {
        string ledger = Path.Combine(testRoot, "guard-ledger.json");
        var registry = new LauncherWorkshopRegistry(ledger);
        string mods = Directory.CreateDirectory(Path.Combine(target.Directory, "mods")).FullName;
        string file = Path.Combine(mods, "guard.dll");
        string retired = Path.Combine(mods, "old.dll");
        string local = Path.Combine(testRoot, "guard.dll");
        File.WriteAllText(local, "local");
        byte[] bytes = [];
        using var http = new HttpClient(new MockZipHandler(() => bytes));
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"kind":"mod","id":"guard","version":"1","packageMode":"mod-package",
            "package":{"url":"workshop/mods/guard.zip"}}]}
            """).Items.Single();
        async Task<ModBatchOperationResult> Install(string value, bool old = false, string layout = "mods-dir")
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            {
                if (old)
                {
                    using var entry = zip.CreateEntry("mods/old.dll").Open();
                    entry.Write("old"u8);
                }
                using var payload = zip.CreateEntry("mods/guard.dll").Open();
                payload.Write(System.Text.Encoding.UTF8.GetBytes(value));
            }
            bytes = buffer.ToArray();
            var package = item with { InstallLayout = layout, SizeBytes = bytes.Length,
                PackageSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() };
            return await LauncherWorkshopStore.SyncModAcrossReposAsync(package, [target], [], null, default,
                registry, http, _ => null, "en");
        }
        bool Import() => LauncherWorkshopStore.ImportLocalModToRepos(local, [target], registry: registry,
            runningProcessChecker: _ => null).Ok;

        foreach (string layout in new[] { "mods-dir", "appdata-mods" })
        {
            string directory = layout == "mods-dir" ? mods :
                Directory.CreateDirectory(LauncherWorkshopStore.ResolveAppDataModsDir(target.Repo, item.Id)).FullName;
            foreach (string suffix in new[] { "", ".disabled" })
            {
                string occupied = Path.Combine(directory, "guard.dll" + suffix);
                File.WriteAllText(occupied, "one");
                var conflict = await Install("one", true, layout);
                Require(!conflict.Ok && conflict.Details.Single().Message.Contains("guard.dll") &&
                    (layout != "mods-dir" || !Import()) && File.ReadAllText(occupied) == "one" &&
                    !File.Exists(Path.Combine(directory, "old.dll")) && !File.Exists(ledger),
                    $"unregistered file adopted: {layout}{suffix} {conflict.Summary}");
                File.Delete(occupied);
            }
        }

        Require((await Install("one", true)).Ok, "ordinary install failed");
        var original = registry.Load().Single();
        Require(LauncherWorkshopStore.ChangeMods([original], false, [], registry, _ => null).Ok, "disable failed");
        string disabled = file + ".disabled", removed = retired + ".disabled";
        byte[] before = File.ReadAllBytes(ledger);
        foreach (string path in new[] { disabled, removed })
        {
            byte[] saved = File.ReadAllBytes(path);
            File.WriteAllText(path, "player edit");
            Require(!(await Install("two")).Ok && File.ReadAllText(path) == "player edit" &&
                File.ReadAllBytes(ledger).SequenceEqual(before), "changed or retired payload was lost");
            File.WriteAllBytes(path, saved);
        }
        var hashless = registry.Load().Single();
        hashless.FileHashes.Clear();
        registry.Save([hashless]);
        Require(!(await Install("two")).Ok && File.ReadAllText(disabled) == "one" &&
            File.ReadAllText(removed) == "old", "hashless record granted ownership");
        File.WriteAllBytes(ledger, before);
        Require((await Install("two")).Ok && !File.Exists(removed) && !File.Exists(file) &&
            File.ReadAllText(disabled) == "two" && !registry.Load().Single().Enabled, "disabled reinstall failed");
        Require(LauncherWorkshopStore.ChangeMods(registry.Load(), true, [], registry, _ => null).Ok, "enable failed");

        // Abandon a real transaction at each boundary. Release the process handles
        // without running in-memory compensation, then use the normal public entry.
        const string relative = "mods/guard.dll";
        string Interrupt(bool create = false, bool register = false)
        {
            using var operation = LauncherRuntime.PortOperation.TryEnterUpdate();
            using var write = LauncherWorkshopStore.AcquireRepoWriteLock!(target.Repo, default).GetAwaiter().GetResult();
            lock (LauncherWorkshopRegistry.MutationGate)
            {
                var records = registry.ReadInventory();
                var previous = records.Single();
                var next = registry.Load().Single();
                next.InstalledAt = DateTimeOffset.UtcNow.ToString("O");
                next.FileHashes[relative] = LauncherWorkshopStore.ComputeFileSha256(local);
                using var transaction = new LauncherWorkshopStore.ModPublication(target.Directory, "");
                transaction.Begin(registry, registry.InventoryStamp(), target, next,
                    new(StringComparer.OrdinalIgnoreCase) { [file] = previous.FileHashes[relative] }, [relative]);
                if (create) transaction.Create(local, file, next.FileHashes[relative]);
                if (register) transaction.Register(registry, records, previous, next);
                return transaction.RecoveryDirectory;
            }
        }

        string folder = Interrupt();
        string journal = Path.Combine(folder, "publication.json");
        string backup = Path.Combine(folder, "prior-0");
        Require(!File.Exists(file) && File.ReadAllText(backup) == "two" && File.Exists(journal),
            "backup without durable plan");
        before = File.ReadAllBytes(ledger);
        string plan = File.ReadAllText(journal);
        async Task Blocked(string reason)
        {
            var result = await Install("three");
            Require(!result.Ok && result.Details.Single().Deployment is
                { Compensation: ModCompensation.Incomplete, RecoveryDirectory: var retained } &&
                retained == folder && File.Exists(journal) && File.Exists(backup), reason + ": " + result.Summary);
        }
        var writeLock = LauncherWorkshopStore.AcquireRepoWriteLock;
        try
        {
            LauncherWorkshopStore.AcquireRepoWriteLock = null;
            await Blocked("recovery without repository lease");
            Require(!File.Exists(file), "restored before acquiring repository lock");
        }
        finally { LauncherWorkshopStore.AcquireRepoWriteLock = writeLock; }
        File.WriteAllText(journal, "{");
        await Blocked("truncated journal");
        string outside = Path.Combine(testRoot, "outside.dll");
        File.WriteAllText(outside, "local");
        File.WriteAllText(journal, plan.Replace(relative, "../outside.dll"));
        await Blocked("path traversal");
        Require(File.ReadAllText(outside) == "local" && !File.Exists(file), "followed journal path");
        File.WriteAllText(journal, plan.Replace(relative, "mods/forged.dll"));
        await Blocked("unregistered restore path");
        Require(!File.Exists(Path.Combine(mods, "forged.dll")), "restored into unowned slot");
        File.WriteAllText(journal, plan);
        File.WriteAllText(backup, "tampered");
        await Blocked("damaged backup");
        File.WriteAllText(backup, "two");
        File.WriteAllText(disabled, "foreign");
        await Blocked("opposite slot occupied");
        File.Delete(disabled);
        File.WriteAllText(file, "edited after crash");
        await Blocked("post-crash edit");
        Require(!Import() && File.ReadAllText(file) == "edited after crash" &&
            File.ReadAllBytes(ledger).SequenceEqual(before), "retry replaced a user edit");
        File.Delete(file);
        var changed = registry.Load().Single();
        changed.Id = "different-owner";
        registry.Save([changed]);
        await Blocked("ledger changed");
        Require(!File.Exists(file), "stale inventory restored a file");
        File.WriteAllBytes(ledger, before);

        // Force a later preflight failure so the restored original is observable.
        File.WriteAllText(retired, "foreign");
        Require(!(await Install("three", true)).Ok && File.ReadAllText(file) == "two" &&
            !Directory.Exists(folder) && File.ReadAllBytes(ledger).SequenceEqual(before), "missing original not recovered");
        File.Delete(retired);
        Interrupt(create: true);
        await Blocked("new bytes without registration");
        Require(File.ReadAllText(file) == "local" && File.ReadAllText(backup) == "two",
            "trusted journal to delete an uncommitted file");
        File.Delete(file);
        Require((await Install("three")).Ok && File.ReadAllText(file) == "three", "could not retry after recovery");
        Interrupt(create: true, register: true);
        File.WriteAllText(file, "player");
        await Blocked("modified committed file");
        Require(File.ReadAllText(file) == "player", "replaced a modified committed file");
        File.WriteAllText(file, "local");
        Require((await Install("four")).Ok && File.ReadAllText(file) == "four" && !Directory.Exists(folder),
            "committed journal not reconciled");
    }

    private static async Task InstalledPackConfigurationAsync(ModTargetBuild target)
    {
        string At(string path) => Path.Combine(target.Directory, path);
        string ledger = At("pack-config-ledger.json");
        var registry = new LauncherWorkshopRegistry(ledger);
        WorkshopInstalledRecord Read() => registry.ReadInventory().Single();
        var archives = new Dictionary<string, string>();
        PackComponent Part(string id, bool required, params string[] requires)
        {
            var archive = archives[id] = At(id + ".zip");
            using (var zip = new ZipArchive(File.Create(archive), ZipArchiveMode.Create))
            using (var file = zip.CreateEntry($"mods/{id}.dat").Open()) file.Write("original"u8);
            return new(id, "1.0", new Dictionary<string, string>(), required, "", "",
                new FileInfo(archive).Length, LauncherWorkshopStore.ComputeFileSha256(archive), requires, "", "");
        }
        var core = Part("core", true);
        var mandatory = Part("mandatory", true);
        var basis = Part("basis", false);
        var addon = Part("addon", false, "basis");
        var skipped = Part("skipped", false);
        var pack = new WorkshopPack("mods-dir", [core, mandatory, basis, addon, skipped], "");
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"kind":"mod","id":"local-config","version":"1","package":{"url":"workshop/mods/demo.zip"}}]}
            """).Items.Single() with { PackageMode = "mod-pack", TargetRepos = [target.Repo], Pack = pack, PackageUrl = null };
        var all = pack.Components.Select(c => c.Id).ToArray();
        string[] Without(string id) => all.Where(key => key != id).ToArray();
        async Task Publish(WorkshopItem entry, WorkshopInstalledRecord? prior, WorkshopPackPlan plan)
        {
            using var operation = LauncherRuntime.PortOperation.TryEnterUpdate();
            var result = await LauncherWorkshopStore.ApplyPackAsync(entry, target, prior, plan, archives,
                "en", default, registry, _ => null);
            Require(result.Ok, "Could not publish configuration fixture: " + result.Message);
        }
        WorkshopOperationResult Configure(WorkshopInstalledRecord expected, string[] selected, string[] pinned) =>
            LauncherWorkshopStore.ConfigureInstalledPack(expected, target, selected, pinned, "en", default, registry, _ => null);
        static bool Rejected(Func<WorkshopPackPlan> makePlan)
        {
            try { makePlan(); return false; }
            catch (InvalidOperationException) { return true; }
        }

        await Publish(item, null, WorkshopPackPlanner.Plan(pack, null, all, [], "en"));
        var legacy = Read();
        Require(legacy.PackComponents is [{ Required: true }, { Required: true }, { Required: false },
            { Required: false }, { Required: false }], "Installation did not record mandatory components.");
        // An older launcher wrote no required flags. Round-trip its exact component digest.
        legacy.PackComponents = legacy.PackComponents!.Select(c => c with { Required = null }).ToList();
        legacy.Sha256 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(legacy.PackComponents)))
            .ToLowerInvariant();
        registry.Save([legacy]);
        Require(!File.ReadAllText(ledger).Contains("\"required\"") &&
            !Configure(legacy, Without("addon"), []).Ok && Configure(legacy, all, ["addon"]).Ok,
            "Legacy ownership permits pinning only.");
        foreach (var archive in archives.Values) File.Delete(archive);
        var old = Read();
        var nextCore = core with { Version = "2.0", Sha256 = new string('a', 64) };
        var nextAddon = addon with { Version = "2.0", Sha256 = new string('b', 64),
            Requires = ["new-dep"], MinCoreVersion = "2.0" };
        var nextSkip = skipped with { Version = "2.0", Sha256 = new string('c', 64) };
        var fresh = basis with { Id = "fresh", Sha256 = new string('d', 64) };
        var upcoming = pack with { Components = [nextCore, mandatory, basis, nextAddon, nextSkip, fresh,
            fresh with { Id = "new-dep" }, fresh with { Id = "needs-upgrade", MinCoreVersion = "2.0" }] };
        var configure = WorkshopPackPlanner.Plan(upcoming, old, [.. all, "fresh"], ["basis"], "en",
            ["skipped"], keepInstalled: true);
        Require(configure.Downloads is [{ Id: "fresh" }] && configure.Pinned.SetEquals(["basis"]) &&
            configure.Retained.Single(c => c.Id == "addon") is
                { Version: "1.0", Pinned: false, SkippedSha256: null, Requires: ["basis"], MinCoreVersion: "" } &&
            configure.Retained.Single(c => c.Id == "core") is { Version: "1.0", Pinned: false, SkippedSha256: null } &&
            configure.Retained.Single(c => c.Id == "skipped").SkippedSha256 == nextSkip.Sha256 &&
            Rejected(() => WorkshopPackPlanner.Plan(upcoming, old, [.. all, "needs-upgrade"], [], "en", keepInstalled: true)) &&
            WorkshopPackPlanner.Plan(upcoming, old, all, [], "en").Downloads.Select(c => c.Id).ToHashSet()
                .SetEquals(["core", "addon", "new-dep", "skipped"]),
            "Configuration upgraded the core, changed policy or resolved a retained component against the new graph.");

        // Only matching archives can fill in the optionality missing from a legacy ledger.
        var reviewed = pack with { Components = [core, mandatory, basis, addon, nextSkip] };
        await Publish(item with { Pack = reviewed, Version = "2" }, old,
            WorkshopPackPlanner.Plan(reviewed, old, all, ["basis"], "en", ["skipped"], keepInstalled: true));
        var saved = Read();
        var keep = Without("addon");
        Require(saved.Version == "1" && saved.PackComponents is [{ Required: true }, { Required: true },
            { Required: false, Pinned: true }, { Required: false }, { Required: null }] &&
            WorkshopPackPlanner.PlanInstalled(saved, keep, [], "en") is { Downloads.Count: 0, Removed: [{ Id: "addon" }] } &&
            new[] { "core", "mandatory", "basis", "skipped" }.All(id =>
                Rejected(() => WorkshopPackPlanner.PlanInstalled(saved, Without(id), [], "en"))) &&
            Rejected(() => WorkshopPackPlanner.PlanInstalled(saved, [.. all, "fresh"], [], "en")) &&
            Rejected(() => WorkshopPackPlanner.PlanInstalled(saved, keep, ["addon"], "en")),
            "Local choices accepted an unknown, required or depended-on component change.");
        string license = Path.Combine(Directory.CreateDirectory(At("mods/ursa_4s")).FullName, "ursa_seat.lic");
        File.WriteAllText(license, "player");
        string file = At("mods/addon.dat");
        var corrupted = Read();
        var components = corrupted.PackComponents!;
        components[1] = components[1] with { Required = false };
        registry.Save([corrupted]);
        Require(!Configure(corrupted, Without("mandatory"), []).Ok && File.Exists(At("mods/mandatory.dat")),
            "Changing a mandatory flag without the matching component digest granted removal rights.");
        registry.Save([saved, new WorkshopInstalledRecord
        {
            Id = "other-mod", Kind = "mod", TargetRepo = target.Repo, InstalledPath = target.Directory,
            Files = ["mods/addon.dat"]
        }]);
        Require(!Configure(saved, keep, []).Ok && File.Exists(file), "Local configuration removed another Mod's file.");
        registry.Save([saved]);
        string stamp = registry.InventoryStamp();
        // Launch is exclusive. Updates may overlap but must serialize each repository's writes.
        using (var launch = LauncherRuntime.PortOperation.TryEnter())
            Require(launch != null && !Configure(saved, keep, []).Ok && registry.InventoryStamp() == stamp,
                "Local configuration bypassed an active launch.");
        var acquire = LauncherWorkshopStore.AcquireRepoWriteLock;
        using (var held = new SemaphoreSlim(0, 1))
        {
            try
            {
                LauncherWorkshopStore.AcquireRepoWriteLock = async (repo, token) =>
                {
                    Require(repo == target.Repo && token.CanBeCanceled, "Unexpected local configuration lock.");
                    await held.WaitAsync(token).ConfigureAwait(false);
                    return new Lease(() => held.Release());
                };
                using var updating = LauncherRuntime.PortOperation.TryEnterUpdate();
                Require(updating != null && !Configure(saved, keep, []).Ok && registry.InventoryStamp() == stamp &&
                    File.Exists(file), "Local configuration bypassed a busy repository.");
            }
            finally { LauncherWorkshopStore.AcquireRepoWriteLock = acquire; }
        }
        Require(!LauncherWorkshopStore.ConfigureInstalledPack(saved, target with { BuildId = "elsewhere" },
            keep, [], "en", default, registry, _ => null).Ok &&
            LauncherWorkshopStore.ConfigureInstalledPack(saved, target, keep, [], "en", default, registry,
                _ => "running").ProcessLocked, "Local configuration bypassed target or process validation.");
        File.WriteAllText(file, "player");
        Require(!Configure(saved, keep, []).Ok && File.ReadAllText(file) == "player" &&
            registry.InventoryStamp() == stamp, "A modified file was removed.");
        File.WriteAllText(file, "original");
        using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
            Require(Configure(saved, keep, []).Deployment?.Compensation == ModCompensation.Restored &&
                File.ReadAllText(file) == "original" && registry.InventoryStamp() == stamp,
                "Local removal did not restore the original after registration failed.");
        using (File.Open(At("mods/core.dat"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Require(Configure(saved, keep, ["skipped"]).Ok, "Could not save a local selection without the archives.");
        var updated = Read();
        Require(!File.Exists(file) && !updated.FileHashes.ContainsKey("mods/addon.dat") &&
            updated.Version == saved.Version && updated.InstallId == saved.InstallId && updated.Sha256 != saved.Sha256 &&
            updated.PackComponents!.Single(c => c.Id == "skipped").Pinned &&
            !Configure(saved, all, []).Ok && Configure(updated, keep, []).Ok &&
            Read().PackComponents!.Single(c => c.Id == "skipped") is { Pinned: false, SkippedSha256: var skip } &&
            skip == nextSkip.Sha256 && File.ReadAllText(license) == "player",
            "Local configuration changed the version, lost a skip or license, or accepted a stale request.");
    }

    // Replay both crash boundaries with the actual before/after records produced by
    // the pack planner. Unlike an upgrade, the file hashes and policies are identical.
    internal static async Task PackRepairRecoveryAsync(ModTargetBuild target, LauncherWorkshopRegistry registry,
        WorkshopInstalledRecord previous, string relative, Func<Task<WorkshopOperationResult>> retry)
    {
        var repaired = registry.ReadInventory().Single();
        Require(repaired.InstalledAt != previous.InstalledAt && repaired.Sha256 == previous.Sha256,
            "A repair needs a distinct commit marker without changing the component selection.");
        string file = Path.Combine(target.Directory, relative);
        string source = Path.Combine(target.Directory, "repair-source.dat");
        File.Copy(file, source);
        string digest = repaired.FileHashes[relative];
        var originalLock = LauncherWorkshopStore.AcquireRepoWriteLock;
        using var operation = LauncherRuntime.PortOperation.TryEnterUpdate();
        Require(operation != null, "Could not acquire the repair operation.");
        bool held = false;
        try
        {
            LauncherWorkshopStore.AcquireRepoWriteLock = (repo, _) =>
            {
                Require(repo == target.Repo && !held && !Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate),
                    "Repair recovery acquired the wrong repository lease.");
                held = true;
                return Task.FromResult<IDisposable>(new Lease(() => held = false));
            };
            foreach (bool registered in new[] { false, true })
            {
                registry.Save([previous]);
                File.Delete(file);
                string folder;
                using (await LauncherWorkshopStore.AcquireRepoWriteLock!(target.Repo, default))
                lock (LauncherWorkshopRegistry.MutationGate)
                {
                    var records = registry.ReadInventory();
                    using var transaction = new LauncherWorkshopStore.ModPublication(target.Directory, "");
                    transaction.Begin(registry, registry.InventoryStamp(), target, repaired,
                        new(StringComparer.OrdinalIgnoreCase), [relative]);
                    transaction.Create(source, file, digest);
                    if (registered) transaction.Register(registry, records, records.Single(), repaired);
                    folder = transaction.RecoveryDirectory;
                    // Dispose the handles but intentionally skip Finish, as on process exit.
                }

                string journal = Path.Combine(folder, "publication.json");
                string stamp = registry.InventoryStamp();
                Require(File.Exists(journal) && !File.Exists(Path.Combine(folder, "prior-0")) &&
                    LauncherWorkshopStore.ComputeFileSha256(file) == digest, "Repair backed up an existing file.");
                // Unregistered bytes must be left alone even if the hash is correct.
                // After registration, a player's subsequent edit must also block recovery.
                if (registered) File.WriteAllText(file, "player edit after repair");
                byte[] occupied = File.ReadAllBytes(file);
                var blocked = await retry();
                Require(!blocked.Ok && blocked.Deployment is
                    { Compensation: ModCompensation.Incomplete, RecoveryDirectory: var retained } &&
                    retained == folder && File.Exists(journal) && registry.InventoryStamp() == stamp &&
                    File.ReadAllBytes(file).SequenceEqual(occupied), "Repair recovery claimed an occupied slot.");

                if (registered)
                {
                    File.Copy(source, file, overwrite: true);
                    var stale = await retry();
                    Require(!stale.Ok && stale.Deployment is
                        { Stage: ModDeploymentStage.Validation, Compensation: ModCompensation.None } &&
                        registry.InventoryStamp() == stamp, "A committed repair was replayed from a stale selection.");
                }
                else
                {
                    File.Delete(file);
                    var retried = await retry();
                    Require(retried.Ok && retried.Record is { } record && record.Sha256 == previous.Sha256 &&
                        record.InstalledAt != previous.InstalledAt, "Retry failed or changed the component selection.");
                }
                Require(!held && !Directory.Exists(folder) && LauncherWorkshopStore.ComputeFileSha256(file) == digest,
                    "Repair recovery left an active journal, leaked a lease or lost the restored file.");
            }
        }
        finally { LauncherWorkshopStore.AcquireRepoWriteLock = originalLock; }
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
            var result = LauncherModRollback.RollbackAsync(next,
                (_, _) => Task.FromResult<IDisposable>(new Lease(() => { })), (_, _) => false).GetAwaiter().GetResult();
            Require(result.Ok && result.SkippedVersion == null, "preference failure preserves restored files");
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
