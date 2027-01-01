using System.IO.Compression;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class PackDeploymentChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync(string testRoot)
    {
        string root = Directory.CreateDirectory(Path.Combine(testRoot, "pack-deployment")).FullName;
        string ledger = Path.Combine(root, "ledger.json");
        var registry = new LauncherWorkshopRegistry(ledger);
        string At(string rel) => Path.Combine(root, rel);
        File.WriteAllText(At("vodka.exe"), "game");
        var build = LauncherInstalledBuilds.Record(new InstalledBuild
        {
            Repo = "skuza-oss/vodka", Version = "0.9.6", BuildId = "pack-tests",
            Directory = root, FileName = "vodka.exe", SizeBytes = 4
        });
        var target = new ModTargetBuild(build.Repo, build.Version, build.BuildId, root, build.FileName);
        var older = target with { Version = "0.7.5", BuildId = "previous", Directory = At("older") };
        var source = new WorkshopInstalledRecord
        {
            Id = LauncherWorkshopStore.EmotesId, Kind = "mod", TargetRepo = older.Repo,
            TargetVersion = older.Version, TargetBuildId = older.BuildId, InstalledPath = older.Directory
        };
        bool Matches(ModTargetBuild candidate) => LauncherWorkshopStore.MatchesDeploymentBuild(source, candidate);
        Require(Matches(older) && !Matches(older with { Version = target.Version }) &&
            !Matches(older with { BuildId = target.BuildId }) && !Matches(older with { Directory = root }),
            "Shared paths, versions or build IDs cannot identify a build-local installation alone.");
        Require(LauncherWorkshopStore.SupportsDeploymentCopy(source, target, [older, target]) &&
            !LauncherWorkshopStore.SupportsDeploymentCopy(source, target, [target]) &&
            !LauncherWorkshopStore.SupportsDeploymentCopy(source, target with { Version = "0.7.5" }, [older]),
            "Migration must check both the live source and the destination version.");
        source.InstallLayout = LauncherWorkshopCatalogParser.LayoutAppDataMods;
        source.InstalledPath = LauncherWorkshopStore.ResolveAppDataModsDir(target.Repo, source.Id);
        Require(Matches(target) && Matches(older) && !Matches(target with { Repo = "other/repo" }) &&
            !LauncherWorkshopStore.SupportsDeploymentCopy(source, target, [older, target]),
            "Repository-shared data is already present, not a build-local copy.");
        var baseline = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"kind":"mod","id":"pack","version":"1","package":{"url":"workshop/mods/demo.zip"}}]}
            """).Items.Single() with { PackageMode = "mod-pack", TargetRepos = [target.Repo], PackageUrl = null };
        var archives = new Dictionary<string, string>();
        PackComponent Package(string id, string version, params string[] files)
        {
            string path = At(id + ".zip");
            using (var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
                foreach (string file in files)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(file).Open());
                    writer.Write(version);
                }
            archives[id] = path;
            return new(id, version, new Dictionary<string, string>(), id == "core", "", "",
                new FileInfo(path).Length, LauncherWorkshopStore.ComputeFileSha256(path), [], "", "");
        }
        Task<WorkshopOperationResult> Apply(WorkshopItem item, WorkshopInstalledRecord? current,
            string[] selected, string[]? pinned = null) =>
            LauncherWorkshopStore.ApplyPackAsync(item, target, current,
                WorkshopPackPlanner.Plan(item.Pack!, current, selected, pinned ?? [], "en"),
                archives, "en", default, registry, _ => null);
        WorkshopInstalledRecord Current() => registry.ReadInventory().Single();

        foreach (string bad in new[] { "../outside.dat", "mods/../outside.dat", "mods/sub/x.dll", "winmm.dll",
            "mods/ursa_4s/ursa_seat.lic", "mods/user.dat:stream.txt", "ursa_data/4s/catalog.json",
            "ursa_data/vfs/platform/data/vehiclehandling.zmt" })
        {
            var archive = Package("core", "1.0", bad);
            var item = baseline with { Pack = new("mods-dir", [archive], "") };
            Require(!(await Apply(item, null, [])).Ok && !File.Exists(ledger), $"Invalid path accepted: {bad}");
        }

        await CheckDeploymentChoiceAsync();
        var core = Package("core", "1.0", "mods/core.dat");
        var car = Package("car", "1.0", "mods/car.dat");
        var initial = baseline with { Pack = new("mods-dir", [core, car], "") };
        File.WriteAllText(At("game_scarlett_master.exe"), "original game");
        Require(!(await Apply(initial, null, [])).Ok && !File.Exists(ledger), "Original game folder accepted.");
        File.Delete(At("game_scarlett_master.exe"));
        var corrupt = initial with { Pack = new("mods-dir", [core with { Sha256 = new string('0', 64) }], "") };
        Require(!(await Apply(corrupt, null, [])).Ok && !File.Exists(ledger), "Unverified archive deployed.");
        var collision = Package("other", "1.0", "mods/CORE.dat");
        var duplicate = baseline with { Pack = new("mods-dir", [core, collision], "") };
        Require(!(await Apply(duplicate, null, ["other"])).Ok && !File.Exists(ledger), "Duplicate path accepted.");

        var first = await Apply(initial, null, ["car"]);
        Require(first.Ok && Current().PackComponents is [{ Id: "core" }, { Id: "car" }], "First install: " + first.Message);
        var damaged = Current();
        File.Delete(At("mods/car.dat"));
        Require(WorkshopPackPlanner.Plan(initial.Pack!, damaged, ["car"], [], "en").Downloads.Count == 0,
            "Applying the current selection must not redeploy an unchanged archive.");
        var repair = WorkshopPackPlanner.PlanRepair(initial.Pack!, damaged, ["car"], "en");
        Require(repair.Downloads is [{ Id: "car" }] && (await LauncherWorkshopStore.ApplyPackAsync(
            initial, target, damaged, repair, archives, "en", default, registry, _ => null)).Ok &&
            File.ReadAllText(At("mods/car.dat")) == "1.0", "Could not restore the missing car independently.");
        var original = Current();
        Require(!(await LauncherWorkshopStore.ApplyPackAsync(initial, target, original,
            repair with { RepairOnly = false }, archives, "en", default, registry, _ => null)).Ok,
            "A normal plan must never overwrite a healthy component with the same archive.");
        Require(!(await LauncherWorkshopStore.InstallPackAsync(initial, target, original, ["car"], [], "en",
            new CancellationToken(canceled: true), repair: ["car"])).Ok,
            "Mixed repair and selection arguments should be rejected before downloading.");
        var nextCore = Package("core", "2.0", "mods/core.dat");
        var nextCar = Package("car", "2.0", "mods/car.dat");
        var update = baseline with { Version = "2", Pack = new("mods-dir", [nextCore, nextCar], "") };
        await CheckUpdateDiscoveryAsync(update, target, Current);
        byte[] before = File.ReadAllBytes(ledger);
        using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = await Apply(update, original, ["car"]);
            Require(!failed.Ok && failed.Deployment is
                { Stage: ModDeploymentStage.Registration, Compensation: ModCompensation.Restored },
                "Failed registration did not roll back: " + failed.Message);
        }
        Require(File.ReadAllBytes(ledger).SequenceEqual(before) && File.ReadAllText(At("mods/car.dat")) == "1.0" &&
            File.ReadAllText(At("mods/core.dat")) == "1.0", "Rollback lost previous pack.");
        var pinned = await Apply(update, original, ["car"], ["car"]);
        Require(pinned.Ok && Current().PackComponents![1] is { Pinned: true, Version: "1.0" } &&
            File.ReadAllText(At("mods/car.dat")) == "1.0" && File.ReadAllText(At("mods/core.dat")) == "2.0",
            "Pinning changed a retained archive: " + pinned.Message);
        Require(!(await Apply(update, original, [])).Ok, "Stale selection changed a newer installation.");
        var retired = baseline with { Pack = new("mods-dir", [nextCore], "") };
        Require((await Apply(retired, Current(), [], ["car"])).Ok && Current().PackComponents!.Count == 2,
            "Retired component lost ownership.");
        File.WriteAllText(At("mods/car.dat"), "player");
        Require(!(await Apply(update, Current(), [])).Ok && File.ReadAllText(At("mods/car.dat")) == "player",
            "User edit was removed.");
        File.WriteAllText(At("mods/car.dat"), "1.0");
        var removal = await Apply(update, Current(), []);
        Require(removal.Ok && !File.Exists(At("mods/car.dat")) && Current().PackComponents!.Count == 1,
            "Removal-only publication failed: " + removal.Message);
        Require(LauncherWorkshopStore.UninstallModRecord(Current(), registry, _ => null).Ok &&
            !File.Exists(At("mods/core.dat")), "Generic pack uninstall failed.");
        Directory.CreateDirectory(At("mods/ursa_4s"));
        string license = At("mods/ursa_4s/ursa_seat.lic");
        File.WriteAllText(license, "player");
        await CheckRepairOnlyAsync();

        Directory.CreateDirectory(At("runtime"));
        var reviewed = Package("core", "0.6.0", "winmm.dll", "native/winmm.dll", "plugins/ursa_core.asi",
            "Ursa_卡密激活器.exe", "mods/ursa_4s/catalog.json", "安装与卡密激活说明.txt");
        var ursa = baseline with { Id = "community.ursa", Pack = new("ursa-v1", [reviewed], "ursa") };
        File.WriteAllText(At("winmm.dll"), "foreign");
        Require(!(await Apply(ursa, null, [])).Ok && File.ReadAllText(At("winmm.dll")) == "foreign" &&
            !File.Exists(At("native/winmm.dll")), "Foreign loader overwritten.");
        File.Delete(At("winmm.dll"));
        registry.Upsert(new WorkshopInstalledRecord
        {
            Kind = "mod", Id = "other", InstalledPath = root, TargetRepo = target.Repo,
            Files = ["native/winmm.dll"]
        });
        Require(!(await Apply(ursa, null, [])).Ok && !File.Exists(At("winmm.dll")),
            "A missing file still owned by another mod was claimed.");
        registry.Remove("mod", "other");
        var installed = await Apply(ursa, null, []);
        Require(installed.Ok && File.ReadAllText(At("runtime/winmm.dll")) == "0.6.0" &&
            Current().Files.Count == 7, "Runtime mapping failed: " + installed.Message);
        var missingProxy = Current();
        File.Delete(At("runtime/winmm.dll"));
        Directory.Delete(At("runtime"));
        var proxyPlan = WorkshopPackPlanner.PlanRepair(ursa.Pack!, missingProxy, ["core"], "en");
        Require((await LauncherWorkshopStore.ApplyPackAsync(ursa, target, missingProxy, proxyPlan, archives,
            "en", default, registry, _ => null)).Ok && File.ReadAllText(At("runtime/winmm.dll")) == "0.6.0" &&
            File.ReadAllText(license) == "player", "Repair must restore the recorded proxy and leave activation alone.");
        var newUrsa = ursa with { MinLauncherVersion = "1.9.0.2",
            Pack = ursa.Pack! with { Components = [reviewed with { Sha256 = new string('a', 64) }] } };
        Require(LauncherWorkshopStore.FindModUpdates([newUrsa], [Current()], [target], new Version(1, 9, 0, 2))
            .Single().ComponentUpdates is [{ Id: "core" }], "An installed Ursa core should be reviewable");
        Directory.CreateDirectory(At("bin"));
        var moved = newUrsa with { Pack = newUrsa.Pack! with
            { Targets = new Dictionary<string, WorkshopPackTarget> { [target.Repo] = new("bin", false, "") } } };
        Require(LauncherWorkshopStore.FindModUpdates([moved], [Current()], [target], new Version(1, 9, 0, 2)).Count == 0,
            "A changed Ursa target prefix requires a new installation");
        Require(LauncherWorkshopStore.UninstallModRecord(Current(), registry, _ => null).Ok &&
            !File.Exists(At("runtime/winmm.dll")) && !File.Exists(At("winmm.dll")) &&
            File.ReadAllText(license) == "player", "Runtime copy or license ownership failure.");
        await CheckUrsa061Async(baseline, target, registry, ledger, archives, Package);
        await CheckUrsaV2Async();
        await CheckNativeCoreAsync(baseline, target, registry, ledger);
        LauncherInstalledBuilds.Forget(target.Repo, target.Version, target.BuildId);

        async Task CheckDeploymentChoiceAsync()
        {
            Require(LauncherPaths.IsInside(testRoot, DownloadPackageCache.Location) &&
                LauncherPaths.IsInside(testRoot, LauncherPaths.DataDir), "Deployment fixture must stay isolated.");
            PackComponent Part(string id) => Package(id, "1.0", $"mods/{id}.dat") with
                { PackageUrl = $"https://dl.ramirinko.top/workshop/test/{id}.zip" };
            var pack = new WorkshopPack("mods-dir", [Part("core"), Part("sound"),
                Part("car") with { Requires = ["sound"] }, Part("optional")], "");
            var item = baseline with { Pack = pack };
            bool Supports(WorkshopItem candidate) => LauncherWorkshopStore.SupportsDeploymentPack(candidate, target);
            Require(Supports(item) && !item.TryPackage(out _) && !Supports(item with { TargetRepos = [] }) &&
                !Supports(item with { MinLauncherVersion = "9999.0" }) &&
                !Supports(item with { Pack = pack with { Components = [pack.Components[1]] } }) &&
                !Supports(item with { Pack = pack with { Components = [pack.Components[0] with { Sha256 = "" }] } }) &&
                !Supports(item with { Id = "community.ursa", Pack = new("ursa-v1", pack.Components, "ursa",
                    new Dictionary<string, WorkshopPackTarget> { [target.Repo] = new("bin", false, "") }) }),
                "Deployment offered a pack without a compatible target or required, verified core.");
            Require(!Supports(item with { Id = "community.ursa", Pack = new("ursa-v2", pack.Components, "ursa") }),
                "The general component gallery must not offer multiplayer's Ursa v2 setup.");
            foreach (var part in pack.Components)
            {
                await WorkshopPackageCache.RememberAsync(archives[part.Id], part.Sha256, part.SizeBytes, default);
                Require(DownloadPackageCache.Contains(part.Sha256, part.SizeBytes), "Fixture archive not cached.");
            }

            var originalLock = LauncherWorkshopStore.AcquireRepoWriteLock;
            var writer = new LauncherPortOperation();
            int writes = 0;
            var inventory = LauncherWorkshopRegistry.Default();
            string[] choice = ["core", "car"];
            Task<WorkshopOperationResult> Install(string[]? selection, CancellationToken token = default) =>
                LauncherWorkshopStore.InstallDeploymentPackUnderOperationAsync(item, target, selection, "en", token);
            try
            {
                using var launch = LauncherRuntime.PortOperation.TryEnter();
                using var cancel = new CancellationTokenSource();
                LauncherWorkshopStore.AcquireRepoWriteLock = (repo, _) =>
                {
                    Require(repo == target.Repo && LauncherRuntime.PortOperation.IsBusy, "Wrong deployment lease.");
                    if (++writes == 1) cancel.Cancel();
                    return Task.FromResult(writer.TryEnter() ?? throw new InvalidOperationException("Leaked write lease."));
                };
                Require(launch != null && !(await LauncherWorkshopStore.InstallPackAsync(item, target, null, choice, [],
                    "en", default)).Ok, "Standalone installer bypassed an exclusive launch.");
                Require(!(await Install(null)).Ok && !(await Install([])).Ok && !(await Install(["car"])).Ok &&
                    !(await Install(["core", "retired"])).Ok && writes == 0, "Invalid choice reached publication.");
                try { await Install(choice, cancel.Token); throw new InvalidOperationException("Ignored cancellation."); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                Require(!writer.IsBusy && !File.Exists(At("mods/core.dat")), "Cancelled pack changed the build.");
                var result = await Install(choice);
                var deployed = inventory.ReadInventory().Single(r => r.Id == item.Id);
                Require(LauncherWorkshopStore.MatchesDeploymentBuild(deployed, target) &&
                    !LauncherWorkshopStore.MatchesDeploymentBuild(deployed, target with { BuildId = "other" }) &&
                    !LauncherWorkshopStore.SupportsDeploymentCopy(deployed, older, [target, older]),
                    "A pack must belong to exactly one build and cannot be copied as a single mod.");
                Require(result.Ok && result.DownloadedComponentCount == 3 && writes == 2 && !writer.IsBusy &&
                    deployed.PackComponents is
                        [{ Id: "core" }, { Id: "sound" }, { Id: "car" }] && !File.Exists(At("mods/optional.dat")),
                    "Deployment must install only selected components and dependencies: " + result.Message);
            }
            finally { LauncherWorkshopStore.AcquireRepoWriteLock = originalLock; }
            Require(LauncherWorkshopStore.UninstallModRecord(inventory.ReadInventory().Single(r => r.Id == item.Id),
                inventory, _ => null).Ok, "Deployment fixture uninstall failed.");
        }

        async Task CheckUrsaV2Async()
        {
            string[] binaries = ["winmm.dll", "mods/UrsaBootstrap.dll", "ursa_data/ursa_engine_v061.dll", "Ursa_卡密激活器.exe"];
            const string handling = "ursa_data/vfs/platform/data/vehiclehandling.zmt";
            const string lights = "ursa_data/vfs/stream/rvr_generated/lights_and_vehicleinfo.zmt";
            const string garage = "ursa_data/4s/ursa_garage_store.json";
            WorkshopItem Pack(params PackComponent[] parts) =>
                ursa with { Pack = new("ursa-v2", parts, "ursa") };
            var partialCore = Package("core", "0.9", binaries[..^1]);
            Require(!(await Apply(Pack(partialCore), null, [])).Ok, "Accepted incomplete isolated core.");
            foreach (string forbidden in new[] { "ursa_data/4S/Ursa_Seat.lic", "ursa_data/backup_legacy/archive.dat",
                garage, "ursa_data/4s/ursa_plate_seals.json", "ursa_data/4s/ui_settings.json", "ursa_data/4s/ursa_perf_mode.json",
                "ursa_data/other/URSA_SEAT.LIC", "native/winmm.dll", "plugins/ursa_core.asi",
                "runtime/winmm.dll", "mods/sixm.dll", "mods/sixm_host.dll", "ursa_data/other.dll", "ursa_data/vfs/index.js",
                "ursa_data/tools/other.ps1", "ursa_data/../outside.dat", @"ursa_data\vfs\bad.dat" })
            {
                var invalid = Package("core", "0.9", [.. binaries, forbidden]);
                Require(!(await Apply(Pack(invalid), null, [])).Ok, $"Accepted restricted member {forbidden}");
            }
            var core = Package("core", "0.9", [.. binaries, "ursa_data/f8_zh/index.html",
                "ursa_data/f8_zh/main.js", "ursa_data/f8_zh/style.css", "ursa_data/tools/apply_gpu_preset.ps1"]);
            foreach (string forbidden in new[] { "ursa_data/vfs/side.dll", "ursa_data/f8_zh/extra.js",
                "ursa_data/tools/apply_gpu_preset.ps1", "mods/extra.dat", garage, handling, lights })
                Require(!(await Apply(Pack(core, Package("car", "0.9", forbidden)), null, ["car"])).Ok,
                    $"Accepted privileged addon member {forbidden}");
            core = Package("core", "0.9", [.. binaries, handling, lights, "ursa_data/f8_zh/index.html",
                "ursa_data/f8_zh/main.js", "ursa_data/f8_zh/style.css", "ursa_data/tools/apply_gpu_preset.ps1"]);
            var item = Pack(core, Package("car", "0.9", "ursa_data/vfs/car.zft", "ursa_data/4s/carpacks/car/info.json"));
            Directory.CreateDirectory(At("runtime"));
            Directory.CreateDirectory(At("plugins"));
            Directory.CreateDirectory(At("ursa_data/4s"));
            string first = At("plugins/ursa_core.asi"), second = At("mods/ursa_core.asi");
            string seat = At("ursa_data/4s/ursa_seat.lic");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            File.WriteAllText(seat, "owned by player");
            File.WriteAllText(At(garage), "garage");
            registry.Upsert(new WorkshopInstalledRecord
            {
                Kind = "mod", Id = "other", InstalledPath = root, TargetRepo = target.Repo,
                Files = ["mods/ursa_core.asi"]
            });
            Require(!(await Apply(item, null, ["car"])).Ok && File.Exists(first) && File.Exists(second),
                "Foreign legacy ownership was ignored.");
            registry.Remove("mod", "other");
            using (File.OpenRead(second))
                Require(!(await Apply(item, null, ["car"])).Ok && File.Exists(first) && File.Exists(second),
                    "A failed second move did not restore the first loose core.");
            var result = await Apply(item, null, ["car"]);
            Require(result.Ok && !File.Exists(first) && !File.Exists(second) &&
                File.ReadAllText(At("runtime/winmm.dll")) == "0.9" &&
                LauncherWorkshopStore.ValidPackInventory(Current()), "Isolated deployment failed. " + result.Message);
            File.WriteAllText(At(handling), "merged");
            File.WriteAllText(At(lights), "merged");
            Require(LauncherWorkshopStore.GetModHealth(Current(), true) == ModHealth.Ready,
                "Published v2 tables must tolerate verified runtime merges.");
            var changed = Current();
            changed.PackLayout = "ursa-v1";
            Require(!LauncherWorkshopStore.ValidPackInventory(changed), "A v2 ledger cannot be relabeled as v1.");
            var forged = Current();
            forged.DisabledFiles.Add("mods/unrelated.dll.disabled");
            Require(!LauncherWorkshopStore.ValidPackInventory(forged), "Accepted an unowned disabled DLL.");
            Require(LauncherWorkshopStore.SetModEnabled(Current(), false, registry, _ => null).Ok &&
                LauncherWorkshopStore.ValidPackInventory(Current()) &&
                File.Exists(At("mods/UrsaBootstrap.dll" + LauncherWorkshopStore.DisabledSuffix)) &&
                LauncherWorkshopStore.SetModEnabled(Current(), true, registry, _ => null).Ok &&
                File.Exists(At("mods/UrsaBootstrap.dll")), "Could not toggle isolated core.");
            Require(LauncherWorkshopStore.UninstallModRecord(Current(), registry, _ => null).Ok &&
                !File.Exists(At("mods/UrsaBootstrap.dll")) && File.ReadAllText(seat) == "owned by player" &&
                !File.Exists(At(handling)) && !File.Exists(At(lights)) && File.ReadAllText(At(garage)) == "garage" &&
                Directory.GetFiles(At("ursa_data/backup_legacy"), "*.asi.bak").Select(File.ReadAllText)
                    .ToHashSet().SetEquals(["first", "second"]), "Uninstall changed the seat or legacy backup.");
            Directory.CreateDirectory(At("bin"));
            var nested = item with { Pack = item.Pack! with
                { Targets = new Dictionary<string, WorkshopPackTarget> { [target.Repo] = new("bin", false, "") } } };
            string Bin(string member) => At("bin/" + member);
            Require((await Apply(nested, null, ["car"])).Ok && Current().PackTargetPrefix == "bin",
                "Explicit v2 bin profile did not use the verified directory.");
            var own = Current();
            File.WriteAllText(Bin(handling), "shared");
            File.WriteAllText(Bin(lights), "merged");
            registry.Upsert(new WorkshopInstalledRecord
            {
                Kind = "mod", Id = "second-owner", InstalledPath = At("bin"), TargetRepo = target.Repo,
                Files = [handling]
            });
            Require(LauncherWorkshopStore.UninstallModRecord(own, registry, _ => null).Ok &&
                File.ReadAllText(Bin(handling)) == "shared" && !File.Exists(Bin(lights)) &&
                !File.Exists(Bin("mods/UrsaBootstrap.dll")), "V2 uninstall ignored the bin alias.");
            registry.Remove("mod", "second-owner");
            Console.WriteLine("PASS  Ursa v2 path policy, quarantine rollback, publication, toggle, bin aliases and uninstall");
        }

        async Task CheckRepairOnlyAsync()
        {
            var basis = Package("core", "1.0", "mods/core.dat");
            var addon = Package("addon", "1.0", "mods/restore.dat", "mods/sibling.dat");
            var skipped = Package("skipped", "1.0", "mods/skipped.dat");
            var retiredPart = Package("retired", "1.0", "mods/retired.dat");
            string[] chosen = ["addon", "skipped", "retired"];
            var originalPack = baseline with { Pack = new("mods-dir", [basis, addon, skipped, retiredPart], "") };
            Require((await Apply(originalPack, null, chosen)).Ok, "Could not create repair fixture.");
            var prior = Current();
            var skippedRelease = skipped with { Version = "2.0", Sha256 = new string('b', 64) };
            var settings = new WorkshopPack("mods-dir", [basis, addon, skippedRelease, retiredPart], "");
            var policy = WorkshopPackPlanner.Plan(settings, prior, chosen, ["addon"], "en", skip: ["skipped"]);
            Require((await LauncherWorkshopStore.ApplyPackAsync(baseline with { Pack = settings }, target, prior,
                policy, archives, "en", default, registry, _ => null)).Ok, "Could not save repair fixture policies.");
            var saved = Current();
            var incoming = new WorkshopPack("mods-dir", [
                basis with { Version = "2.0", Sha256 = new string('c', 64) },
                addon with { Version = "2.0", Requires = ["mandatory"] }, skippedRelease,
                basis with { Id = "mandatory", Sha256 = new string('d', 64) }], "");
            var latest = baseline with { Version = "2", Pack = incoming };
            bool Rejected(WorkshopPack catalog, params string[] ids)
            {
                try { WorkshopPackPlanner.PlanRepair(catalog, saved, ids, "en"); return false; }
                catch (InvalidOperationException) { return true; }
            }

            var component = saved.PackComponents!.Single(c => c.Id == "addon");
            Require(!LauncherWorkshopStore.NeedsPackRepair(saved, component) && Rejected(incoming, "addon"),
                "A healthy component was scheduled for repair.");
            const string restorePath = "mods/restore.dat";
            string missing = At(restorePath), sibling = At("mods/sibling.dat");
            File.Delete(missing);
            Require(LauncherWorkshopStore.NeedsPackRepair(saved, component) &&
                Rejected(incoming, "addon", "mandatory") &&
                Rejected(incoming with { Components = [basis] }, "addon") &&
                Rejected(incoming with { Components = [basis, addon with { Sha256 = new string('e', 64) }] }, "addon"),
                "Repair must reject new, retired or changed payloads.");
            var plan = WorkshopPackPlanner.PlanRepair(incoming, saved, ["addon"], "en");
            Require(plan.RepairOnly && plan.Downloads is [{ Id: "addon" }] && plan.Removed.Count == 0 &&
                plan.Pinned.SetEquals(["addon"]) && plan.Retained.Count == 3 &&
                plan.Retained.Single(c => c.Id == "skipped").SkippedSha256 == skippedRelease.Sha256,
                "Repair changed the selected components or update policy.");
            Task<WorkshopOperationResult> Restore() => LauncherWorkshopStore.ApplyPackAsync(latest, target, saved,
                plan, new Dictionary<string, string> { ["addon"] = archives["addon"] }, "en", default, registry, _ => null);
            File.WriteAllText(sibling, "player");
            Require(!(await Restore()).Ok && !File.Exists(missing) && File.ReadAllText(sibling) == "player",
                "Repair ignored a local edit.");
            File.WriteAllText(sibling, "1.0");
            File.WriteAllText(missing, "1.0");
            Require(!(await Restore()).Ok && File.Exists(missing), "Outdated repair plan rewrote a healthy component.");
            File.Delete(missing);
            using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failed = await Restore();
                Require(!failed.Ok && failed.Deployment?.Compensation == ModCompensation.Restored &&
                    !File.Exists(missing), "Failed repair registration did not undo file creation.");
            }
            using (File.Open(sibling, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (File.Open(license, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Require((await Restore()).Ok && File.ReadAllText(missing) == "1.0",
                    "Repair must only write missing files, leaving read-locked siblings intact.");
                await ModPublicationChecks.PackRepairRecoveryAsync(target, registry, saved, restorePath, Restore);
            }
            var after = Current();
            after.InstalledAt = saved.InstalledAt;
            Require(JsonSerializer.Serialize(after) == JsonSerializer.Serialize(saved) &&
                File.ReadAllText(sibling) == "1.0" && File.ReadAllText(license) == "player" &&
                !LauncherWorkshopStore.NeedsPackRepair(after, component),
                "Repair or recovery changed the inventory, version preferences, healthy sibling or player license.");
            Require(LauncherWorkshopStore.UninstallModRecord(Current(), registry, _ => null).Ok,
                "Could not uninstall repaired fixture.");
        }
    }

    private static async Task CheckUpdateDiscoveryAsync(WorkshopItem incoming, ModTargetBuild target,
        Func<WorkshopInstalledRecord> read)
    {
        var current = read();
        // Replacing archives without bumping the pack version is supported.
        var item = incoming with { Version = current.Version, MinLauncherVersion = "1.9.0.2" };
        var launcher = new Version(1, 9, 0, 2);
        var older = new Version(1, 9, 0, 1);
        void Expect(bool expected, WorkshopInstalledRecord record, ModTargetBuild build,
            string reason, WorkshopItem? candidate = null, Version? version = null)
        {
            candidate ??= item;
            version ??= launcher;
            var updates = LauncherWorkshopStore.FindModUpdates([candidate], [record], [build], version);
            var card = LauncherWorkshopStore.InspectModInstalls(candidate, [record], [build], version);
            Require(card.HasUpdate == expected && card.OutdatedRepoCount == updates.Count &&
                updates.Count == (expected ? 1 : 0), "Discovery / update center disagree: " + reason);
            if (version == launcher)
                Require(LauncherWorkshopStore.HasVersionBlockedModUpdate(candidate, [record], [build], older) == expected &&
                    !LauncherWorkshopStore.HasVersionBlockedModUpdate(candidate, [record], [build], launcher),
                    "Disabled update label disagrees with pack eligibility: " + reason);
        }

        Expect(true, current, target, "same-version archive refresh");
        var damaged = read();
        damaged.FileHashes.Remove(damaged.Files[0]);
        Expect(false, damaged, target, "incomplete file ownership ledger");
        // An accepted plan reaches the cancellation check at its first download.
        // Invalid ledgers must be rejected before any transfer can be attempted.
        Require(!(await LauncherWorkshopStore.InstallPackAsync(incoming, target, damaged, ["car"], [], "en",
            new CancellationToken(canceled: true))).Ok, "An incomplete ledger reached download planning.");
        Expect(false, current, target, "old launcher", version: older);
        Expect(false, current, target, "unsupported repository", item with { TargetRepos = ["other/build"] });
        Expect(false, current, target with { Version = "2.0" }, "changed build version");
        Expect(false, current, target with { BuildId = "new" }, "changed build ID");
        Expect(false, current, target with { Directory = Path.Combine(target.Directory, "mods") }, "legacy path alias");
        var disabled = read();
        disabled.Enabled = false;
        Expect(false, disabled, target, "disabled pack");
        var skipped = read();
        var parts = skipped.PackComponents!;
        parts[0] = parts[0] with { SkippedSha256 = item.Pack!.Components[0].Sha256 };
        parts[1] = parts[1] with { Pinned = true };
        Expect(false, skipped, target, "skipped core and pinned add-on");

        var other = read();
        var otherTarget = target with { Directory = Path.Combine(target.Directory, "second"), BuildId = "second" };
        other.TargetBuildId = otherTarget.BuildId;
        other.InstalledPath = otherTarget.Directory;
        other.InstallId = Guid.NewGuid().ToString("N");
        Expect(false, other, otherTarget, "missing installation");
        Directory.CreateDirectory(Path.Combine(other.InstalledPath, "mods"));
        File.WriteAllText(Path.Combine(other.InstalledPath, "mods", "core.dat"), "1.0");
        File.WriteAllText(Path.Combine(other.InstalledPath, "mods", "car.dat"), "1.0");
        var otherParts = other.PackComponents!;
        otherParts[1] = otherParts[1] with { Pinned = true };
        var updates = LauncherWorkshopStore.FindModUpdates([item, item], [current, read(), other],
            [target, otherTarget], launcher);
        Require(updates.Count == 2 && WorkshopModUpdate.ModCount(updates) == 1 &&
            updates.Single(u => u.Build == target).ComponentUpdates.Count == 2 &&
            WorkshopModUpdate.InScope(updates, [other]).Single().ComponentUpdates is [{ Id: "core" }],
            "Duplicate records should not double-count a pack or leak pins between builds");
        Require(!LauncherWorkshopStore.CanUpdateMod(current, item), "Pack entered ordinary archive update path");

        var ordinary = new WorkshopModUpdate(item with
        {
            Id = "ordinary", Pack = null, PackageMode = "mod-package", Version = "2.0",
            PackageUrl = "workshop/mods/ordinary.zip", PackageSha256 = new string('a', 64), SizeBytes = 123
        }, new WorkshopInstalledRecord
        {
            Kind = "mod", Id = "ordinary", Version = "1.0", InstalledPath = target.Directory, TargetRepo = target.Repo
        }, target);
        // Ordinary cards do not need a pack build cache in order to show a disabled update.
        bool Blocked(WorkshopItem candidate) =>
            LauncherWorkshopStore.HasVersionBlockedModUpdate(candidate, [ordinary.Installed], [], older);
        Require(Blocked(ordinary.Item) &&
            !LauncherWorkshopStore.HasVersionBlockedModUpdate(ordinary.Item, [ordinary.Installed], [], launcher) &&
            !LauncherWorkshopStore.HasVersionBlockedModUpdate(ordinary.Item, [], [], older) &&
            !LauncherWorkshopStore.InspectModInstalls(ordinary.Item, [ordinary.Installed], [], older).HasUpdate &&
            LauncherWorkshopStore.FindModUpdates([ordinary.Item], [ordinary.Installed], [target], older).Count == 0,
            "An older launcher may show the ordinary update label but cannot schedule the update.");
        Require(!Blocked(ordinary.Item with { Version = ordinary.Installed.Version }) &&
            !Blocked(ordinary.Item with { MinLauncherVersion = "?" }) &&
            !Blocked(ordinary.Item with { PackageSha256 = null }),
            "A current installation or invalid listing is not a version-blocked update.");
        var originalSkip = LauncherWorkshopStore.IsModVersionSkipped;
        try
        {
            LauncherWorkshopStore.IsModVersionSkipped = (id, version) => id == "ordinary" && version == "2.0";
            Require(!Blocked(ordinary.Item), "A skipped ordinary release must not show a disabled update.");
        }
        finally { LauncherWorkshopStore.IsModVersionSkipped = originalSkip; }
        var applied = new List<string>();
        var results = await LauncherWorkshopStore.RunModUpdatesAsync([updates[0], ordinary], "not applicable",
            (entry, _) =>
            {
                applied.Add(entry.Item.Id);
                return Task.FromResult((true, ""));
            }, default);
        Require(ordinary.ComponentUpdates.Count == 0 && applied is ["ordinary"] && results.Count == 2 &&
            !results.Single(r => r.Update.Item.Pack != null).Ok, "Batch runner must never apply a pack as a ZIP");
    }
}
