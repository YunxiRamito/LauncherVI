using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class PackDeploymentChecks
{
    // The shared fixture writes the version string into each ZIP member, including DLLs.
    private static async Task CheckUrsa061Async(WorkshopItem template, ModTargetBuild target,
        LauncherWorkshopRegistry registry, string ledger, IReadOnlyDictionary<string, string> archives,
        Func<string, string, string[], PackComponent> package)
    {
        const string bootstrap = "mods/UrsaBootstrap.dll";
        const string engine = "ursa_data/ursa_engine_v061.dll";
        const string legacy = "plugins/ursa_core.asi";
        const string activator = "Ursa_卡密激活器.exe";
        const string car = "ursa_su7u";
        const string vehicle = "stream/vehicles/ursa_su7u/addon/ursa_su7u.zft";
        const string replacement = "mods/stream/seasparrow.zft";
        const string handling = "platform/data/vehiclehandling.zmt";
        const string lights = "stream/rvr_generated/lights_and_vehicleinfo.zmt";
        const string snapshot = "ursa_data/4s/base_snapshot/vehiclehandling.zmt";
        const string license = "ursa_data/4s/ursa_seat.lic";
        const string garage = "ursa_data/4s/ursa_garage_store.json";
        string[] tables = ["ursa_data/vfs/" + handling, "ursa_data/vfs/" + lights];
        string[] coreFiles = ["winmm.dll", "native/winmm.dll", bootstrap, engine, activator, .. tables,
            "ursa_data/4s/catalog.json", "ursa_data/4s/base_snapshot/catalog.json", snapshot,
            "ursa_data/4s/base_snapshot/lights_and_vehicleinfo.zmt",
            "ursa_data/vfs/stream/vehicles/ursa_null/addon/rim_ursa_null.zdr"];
        string At(string rel) => Path.Combine(target.Directory, rel);
        bool Has(string rel, string value) => File.ReadAllText(At(rel)) == value;
        WorkshopInstalledRecord Current() => registry.ReadInventory().Single();
        WorkshopItem Release(PackComponent core, params PackComponent[] extras) => template with
        {
            Id = "community.ursa", Version = core.Version, Pack = new("ursa-v1", [core, .. extras], "ursa")
        };
        Task<WorkshopOperationResult> Apply(WorkshopItem item, WorkshopInstalledRecord? previous, params string[] selected) =>
            LauncherWorkshopStore.ApplyPackAsync(item, target, previous,
                WorkshopPackPlanner.Plan(item.Pack!, previous, selected, [], "en"), archives, "en", default, registry, _ => null);

        foreach (string invalid in new[] { legacy, license, garage, "ursa_data/4s/ui_settings.json",
            "ursa_data/4s/forbidden.ini", "ursa_data/vfs/extra.dll", "mods/" + vehicle })
        {
            var bad = Release(package("core", "0.6.1", [.. coreFiles, invalid]));
            Require((await Apply(bad, null)) is { Ok: false, Deployment.Stage: ModDeploymentStage.Staging } &&
                !File.Exists(At(bootstrap)), "Unreviewed Ursa core member accepted: " + invalid);
        }
        foreach (string missing in new[] { engine, bootstrap, activator, "winmm.dll", "native/winmm.dll" })
            Require(!(await Apply(Release(package("core", "0.6.1", coreFiles.Except([missing]).ToArray())), null)).Ok,
                "Incomplete Ursa core installed without " + missing);

        // The previous VODKA uninstall pruned the empty runtime directory.
        Directory.CreateDirectory(At("runtime"));
        var old = Release(package("core", "0.6.0", ["winmm.dll", "native/winmm.dll", legacy, activator,
                "mods/" + handling, "mods/ursa_4s/catalog.json"]),
            package(car, "0.6.0", ["mods/" + vehicle]) with { Requires = ["core"], MinCoreVersion = "0.6.0" },
            package("ursa_x2", "0.6.0", [replacement]) with
                { Requires = ["core"], MinCoreVersion = "0.6.0", Replaces = "vehicle:seasparrow" });
        Require((await Apply(old, null, car, "ursa_x2")).Ok && Has("runtime/winmm.dll", "0.6.0"),
            "Legacy Ursa fixture failed to install.");
        var before = Current();
        var addon = package(car, "0.6.1", ["ursa_data/vfs/" + vehicle, "ursa_data/4s/vehicles/ursa_su7u.png"])
            with { Requires = ["core"], MinCoreVersion = "0.6.1" };
        var release = Release(package("core", "0.6.1", coreFiles), addon);
        string[] selected = ["core", car, "ursa_x2"];
        Require(LauncherWorkshopStore.ConfigureInstalledPack(before, target, selected, ["ursa_x2"], "en",
            default, registry, _ => null).Ok, "Could not pin the legacy X2.");
        File.Delete(At("mods/" + vehicle));
        var pinned = Current();
        Require(!WorkshopPackPlanner.HasUpdate(release.Pack!, pinned) &&
            LauncherWorkshopStore.ConfigureInstalledPack(pinned, target, selected, [], "en",
                default, registry, _ => null).Ok && !File.Exists(At("mods/" + vehicle)) &&
            Has(replacement, "0.6.0") && WorkshopPackPlanner.HasUpdate(release.Pack!, Current()),
            "Unpinning a legacy component must not need a complete or downloadable 0.6.0 pack.");
        before = Current();
        Require(!LauncherWorkshopStore.ConfigureInstalledPack(before, target, ["core", car], [], "en",
            default, registry, _ => null).Ok && Has(replacement, "0.6.0"),
            "Changing components bypassed the normal missing-file guard.");
        File.WriteAllText(At("mods/" + vehicle), "0.6.0");
        File.WriteAllText(At("mods/" + handling), "local");
        Require(!(await Apply(release, before, car)).Ok && Has("mods/" + handling, "local") &&
            Has(replacement, "0.6.0") && !File.Exists(At(bootstrap)), "Legacy table received a new-layout exemption.");
        File.WriteAllText(At("mods/" + handling), "0.6.0");
        using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var blocked = await Apply(release, before, car);
            Require(!blocked.Ok && blocked.Deployment?.Compensation == ModCompensation.Restored &&
                Has(legacy, "0.6.0") && Has(replacement, "0.6.0") && !File.Exists(At(engine)),
                "Interrupted migration lost the legacy core or retired X2.");
        }
        var migrated = await Apply(release, before, car);
        Require(migrated.Ok && Current().InstallId == before.InstallId &&
            Current().PackComponents is [{ Id: "core" }, { Id: car }] &&
            !File.Exists(At(legacy)) && !File.Exists(At(replacement)) && !File.Exists(At("mods/" + vehicle)) &&
            Has(bootstrap, "0.6.1") && Has("ursa_data/vfs/" + vehicle, "0.6.1") && Has("runtime/winmm.dll", "0.6.1"),
            "Ursa migration did not replace the selected files atomically: " + migrated.Message);
        File.WriteAllText(At(license), "seat");
        File.WriteAllText(At(garage), "save");
        foreach (string invalid in new[] { engine, bootstrap, license, garage, tables[0], "mods/stream/old.zft" })
        {
            var bad = Release(release.Pack!.Components[0], addon, package("other", "0.6.1", [invalid]));
            Require((await Apply(bad, Current(), car, "other")) is { Ok: false, Deployment.Stage: ModDeploymentStage.Staging },
                "An isolated add-on was allowed to stage " + invalid);
        }

        foreach (string table in tables) File.WriteAllText(At(table), "merged-" + table);
        bool Merged() => tables.All(t => Has(t, "merged-" + t));
        Require(LauncherWorkshopStore.GetModHealth(Current(), true) == ModHealth.Ready,
            "Runtime merges made a healthy core look damaged.");
        File.Delete(At(engine));
        var damaged = Current();
        var repair = WorkshopPackPlanner.PlanRepair(release.Pack!, damaged, ["core"], "en");
        await CheckUrsaRecoveryAsync(target, registry, tables[0], () => LauncherWorkshopStore.ApplyPackAsync(
            release, target, damaged, repair, archives, "en", default, registry, _ => null));
        Require(Has(engine, "0.6.1") && Merged(),
            "Repair failed to restore the engine independently of the merged tables.");
        var removed = LauncherWorkshopStore.ConfigureInstalledPack(Current(), target, ["core"], [], "en",
            default, registry, _ => null);
        Require(removed.Ok && !File.Exists(At("ursa_data/vfs/" + vehicle)) && Merged() &&
            (await Apply(release, Current(), car)).Ok && Has("ursa_data/vfs/" + vehicle, "0.6.1") && Merged(),
            "Changing optional vehicles disturbed the runtime merge.");

        var update = Release(package("core", "0.6.1.1", coreFiles), addon);
        File.WriteAllText(At(snapshot), "edited");
        Require(!(await Apply(update, Current(), car)).Ok && Has(snapshot, "edited") && Merged(),
            "The read-only base snapshot was overwritten.");
        File.WriteAllText(At(snapshot), "0.6.1");
        using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = await Apply(update, Current(), car);
            Require(!failed.Ok && failed.Deployment?.Compensation == ModCompensation.Restored &&
                Current().Version == "0.6.1" && Has(engine, "0.6.1") && Merged(),
                "Rollback must restore the actual merged bytes, not the catalog defaults.");
        }
        Require((await Apply(update, Current(), car)).Ok && tables.All(t => Has(t, "0.6.1.1")),
            "Updating the core could not replace its merged tables.");
        foreach (string table in tables) File.WriteAllText(At(table), "merged");
        Require(LauncherWorkshopStore.UninstallModRecord(Current(), registry, _ => null).Ok &&
            !File.Exists(At(bootstrap)) && !File.Exists(At(engine)) && tables.All(t => !File.Exists(At(t))) &&
            Has("mods/ursa_4s/ursa_seat.lic", "player") && Has(license, "seat") && Has(garage, "save"),
            "Uninstall failed to separate managed files from player state.");
        Console.WriteLine("PASS  Ursa migration, optional vehicles, merged tables, rollback and player files");

        var larp = target with { Repo = "gamingwithhomie/larp", BuildId = "pack-larp",
            Directory = Path.Combine(Directory.GetParent(target.Directory)!.FullName, "pack-larp"), FileName = "larp.exe" };
        string Bin(string rel) => Path.Combine(larp.Directory, "bin", rel);
        Directory.CreateDirectory(Bin(""));
        File.WriteAllText(Path.Combine(larp.Directory, larp.FileName), "game");
        LauncherInstalledBuilds.Record(new InstalledBuild { Repo = larp.Repo, Version = larp.Version,
            BuildId = larp.BuildId, Directory = larp.Directory, FileName = larp.FileName, SizeBytes = 4 });
        try
        {
            var item = update with { TargetRepos = [larp.Repo], Pack = update.Pack! with
                { Targets = new Dictionary<string, WorkshopPackTarget> { [larp.Repo] = new("bin", false, "") } } };
            var plan = WorkshopPackPlanner.Plan(item.Pack!, null, [car], [], "en");
            Task<WorkshopOperationResult> Install() => LauncherWorkshopStore.ApplyPackAsync(item, larp, null,
                plan, archives, "en", default, registry, _ => null);
            Directory.CreateDirectory(Path.GetDirectoryName(Bin(tables[0]))!);
            File.WriteAllText(Bin(tables[0]), "foreign");
            Require(!(await Install()).Ok && File.ReadAllText(Bin(tables[0])) == "foreign",
                "A first install claimed an unowned table.");
            File.Delete(Bin(tables[0]));
            var installed = await Install();
            Require(installed.Ok && Current().PackTargetPrefix == "bin" && Current().Files.All(f => f.StartsWith("bin/")) &&
                File.Exists(Bin(engine)) && File.Exists(Bin("ursa_data/vfs/" + vehicle)) &&
                !File.Exists(Path.Combine(larp.Directory, "winmm.dll")), "Wrong LARP target: " + installed.Message);
            File.WriteAllText(Bin(license), "larp-player");
            File.WriteAllText(Bin(garage), "larp-save");
            foreach (string table in tables) File.WriteAllText(Bin(table), "merged");
            string[] dlls = ["winmm.dll", "native/winmm.dll", bootstrap, engine];
            foreach (bool enable in new[] { false, true })
            {
                var result = LauncherWorkshopStore.SetModEnabled(Current(), enable, registry, _ => null);
                var record = Current();
                Require(result.Ok && record.PackTargetPrefix == "bin" && record.Enabled == enable &&
                    LauncherWorkshopStore.ValidPackInventory(record) &&
                    dlls.All(dll => File.Exists(Bin(dll)) == enable &&
                        File.Exists(Bin(dll + LauncherWorkshopStore.DisabledSuffix)) != enable) &&
                    File.Exists(Bin(activator)) && File.ReadAllText(Bin(license)) == "larp-player" &&
                    File.ReadAllText(Bin(garage)) == "larp-save" && tables.All(t => File.ReadAllText(Bin(t)) == "merged"),
                    $"LARP toggle (enabled={enable}) changed the wrong slots: {result.Message}");
            }
            var installedUrsa = Current();
            // The second mod records the same physical table relative to bin, not to the build root.
            registry.Upsert(new WorkshopInstalledRecord
            {
                Kind = "mod", Id = "shared-larp-table", InstalledPath = Bin(""), TargetRepo = larp.Repo,
                Files = [tables[0]]
            });
            Require(LauncherWorkshopStore.GetModHealth(installedUrsa, true) == ModHealth.Ready &&
                LauncherWorkshopStore.UninstallModRecord(installedUrsa, registry, _ => null).Ok &&
                File.ReadAllText(Bin(tables[0])) == "merged" && !File.Exists(Bin(tables[1])) &&
                !File.Exists(Bin(engine)) && File.ReadAllText(Bin(license)) == "larp-player" &&
                File.ReadAllText(Bin(garage)) == "larp-save",
                "The bin profile lost a shared table, a license or a player save.");
            registry.Remove("mod", "shared-larp-table");
        }
        finally { LauncherInstalledBuilds.Forget(larp.Repo, larp.Version, larp.BuildId); }
        Console.WriteLine("PASS  LARP bin mapping and unowned merge protection");
    }

    private static async Task CheckUrsaRecoveryAsync(ModTargetBuild target, LauncherWorkshopRegistry registry,
        string relative, Func<Task<WorkshopOperationResult>> retry)
    {
        // Interrupt an upgrade after moving one merged table, before registering any new bytes.
        var originalLock = LauncherWorkshopStore.AcquireRepoWriteLock;
        using var operation = LauncherRuntime.PortOperation.TryEnterUpdate();
        Require(operation != null, "Could not acquire the Ursa repair operation.");
        string path = Path.GetFullPath(Path.Combine(target.Directory, relative));
        byte[] merged = File.ReadAllBytes(path);
        try
        {
            string lease = Path.Combine(target.Directory, "ursa-test.lock");
            LauncherWorkshopStore.AcquireRepoWriteLock = (_, _) => Task.FromResult<IDisposable>(
                new FileStream(lease, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose));
            string folder;
            using (await LauncherWorkshopStore.AcquireRepoWriteLock(target.Repo, default))
            lock (LauncherWorkshopRegistry.MutationGate)
            {
                var next = registry.ReadInventory().Single();
                next.Version = "0.6.1.1";
                using var transaction = new LauncherWorkshopStore.ModPublication(target.Directory, "");
                transaction.Begin(registry, registry.InventoryStamp(), target, next,
                    new(StringComparer.OrdinalIgnoreCase) { [path] = LauncherWorkshopStore.ComputeFileSha256(path) }, [relative]);
                folder = transaction.RecoveryDirectory;
                // Close the handles without calling Finish, as on process exit.
            }
            string backup = Path.Combine(folder, "prior-0");
            File.WriteAllText(backup, "damaged");
            var blocked = await retry();
            Require(!blocked.Ok && blocked.Deployment?.Compensation == ModCompensation.Incomplete &&
                !File.Exists(path) && File.ReadAllText(backup) == "damaged",
                "Recovery accepted a corrupted backup of a merged table.");
            File.WriteAllBytes(backup, merged);
            var recovered = await retry();
            Require(recovered.Ok && !Directory.Exists(folder) && File.ReadAllBytes(path).SequenceEqual(merged),
                "Recovery lost the merged table's actual bytes: " + recovered.Message);
        }
        finally { LauncherWorkshopStore.AcquireRepoWriteLock = originalLock; }
    }
}
