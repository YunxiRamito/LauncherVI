using System.IO.Compression;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class PackDeploymentChecks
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

        foreach (string bad in new[] { "../outside.dat", "mods/../outside.dat", "mods/x.dll", "winmm.dll",
            "mods/ursa_4s/ursa_seat.lic", "mods/user.dat:stream.txt" })
        {
            var archive = Package("core", "1.0", bad);
            var item = baseline with { Pack = new("mods-dir", [archive], "") };
            Require(!(await Apply(item, null, [])).Ok && !File.Exists(ledger), $"Invalid path accepted: {bad}");
        }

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
        var repair = WorkshopPackPlanner.Plan(initial.Pack!, damaged, ["car"], [], "en", repair: ["car"]);
        Require(repair.Downloads is [{ Id: "car" }] && (await LauncherWorkshopStore.ApplyPackAsync(
            initial, target, damaged, repair, archives, "en", default, registry, _ => null)).Ok &&
            File.ReadAllText(At("mods/car.dat")) == "1.0", "Could not restore the missing car independently.");
        var original = Current();
        var nextCore = Package("core", "2.0", "mods/core.dat");
        var nextCar = Package("car", "2.0", "mods/car.dat");
        var update = baseline with { Version = "2", Pack = new("mods-dir", [nextCore, nextCar], "") };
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

        Directory.CreateDirectory(At("runtime"));
        Directory.CreateDirectory(At("mods/ursa_4s"));
        string license = At("mods/ursa_4s/ursa_seat.lic");
        File.WriteAllText(license, "player");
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
        Require(LauncherWorkshopStore.UninstallModRecord(Current(), registry, _ => null).Ok &&
            !File.Exists(At("runtime/winmm.dll")) && !File.Exists(At("winmm.dll")) &&
            File.ReadAllText(license) == "player", "Runtime copy or license ownership failure.");
        LauncherInstalledBuilds.Forget(target.Repo, target.Version, target.BuildId);
    }
}
