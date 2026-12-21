using LauncherVI;
using LauncherVI.Engine;

internal static class InventoryChecks
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    // This diagnostic only writes disposable indexes and a temporary, inert target.
    // Never pass a live registry or target to mutation APIs from this path.
    internal static void Preview(string root, string original, string? output = null)
    {
        string ledger = Path.Combine(root, "inventory-preview.json");
        File.Copy(Path.Combine(original, "workshop-installed.json"), ledger);
        Directory.CreateDirectory(LauncherPaths.DataDir);
        File.Copy(Path.Combine(original, "launcher-builds.json"), LauncherInstalledBuilds.StoreFile);
        var registry = new LauncherWorkshopRegistry(ledger);
        int priorCount = registry.Load().Count;
        int recovered = LauncherWorkshopStore.RecoverModRecords(registry);
        Console.WriteLine($"Recovered {recovered} records in the isolated registry.");
        Require(LauncherWorkshopStore.RecoverModRecords(registry) == 0, "non-idempotent recovery");
        foreach (var group in registry.Load().Where(r => r.Kind == "mod")
            .GroupBy(r => (r.TargetVersion, State: LauncherWorkshopStore.GetModHealth(r, true))))
            Console.WriteLine($"{group.Key.TargetVersion} {group.Key.State}: {group.Count()} packages, {group.Sum(r => r.Files.Count)} files.");

        if (output != null)
        {
            Require(LauncherWorkshopRegistry.SameNormalizedPath(Path.GetTempPath(), Path.GetDirectoryName(output)) &&
                Path.GetFileName(output) == "recovered-records.json", "output must be in the test temp directory");
            // Preserve any unknown application fields byte-for-value, append only new rows.
            string source = recovered == 0 ? ledger : ledger + ".pre-recovery.bak";
            var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(source))!.AsObject();
            var rows = data["records"]!.AsArray();
            Require(rows.Count == priorCount, "invalid ledger");
            foreach (var candidate in registry.Load().Skip(priorCount))
                rows.Add(System.Text.Json.JsonSerializer.SerializeToNode(candidate));
            using var file = File.Open(output, FileMode.CreateNew, FileAccess.Write);
            System.Text.Json.JsonSerializer.Serialize(file, data, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            return;
        }
        var missing = registry.Load().Where(r => r.Kind == "mod" &&
            LauncherWorkshopStore.GetModHealth(r) == ModHealth.Missing).ToArray();
        foreach (var batch in missing.GroupBy(r => (r.TargetRepo, r.TargetVersion, r.TargetBuildId)))
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllText(Path.Combine(folder, "test.exe"), "mock");
            var key = batch.Key;
            LauncherInstalledBuilds.Record(new InstalledBuild { Directory = folder, FileName = "test.exe", SizeBytes = 4,
                Repo = key.TargetRepo, Version = key.TargetVersion, BuildId = key.TargetBuildId });
            foreach (var rec in batch)
            {
                registry.RemoveRecord(rec);
                rec.InstalledPath = folder;
                registry.Upsert(rec);
            }
            foreach (var rec in LauncherWorkshopStore.OrderForRepair(batch))
            {
                var result = LauncherWorkshopStore.RepairMod(rec, "en", registry, _ => null);
                Require(result.Ok && LauncherWorkshopStore.GetModHealth(rec, true) == ModHealth.Ready,
                    $"Repair failed for {rec.Id}: {result.Message}");
            }
            Console.WriteLine($"Simulated repair in disposable target: {batch.Count()} packages, {batch.Sum(r => r.Files.Count)} files.");
        }
    }

    internal static void Run(string root)
    {
        string ledger = Path.Combine(root, "inventory.json");
        var reg = new LauncherWorkshopRegistry(ledger);
        InstalledBuild Build(string version, string repo = "demo/inventory")
        {
            string dir = Path.Combine(root, "inventory", version);
            Directory.CreateDirectory(Path.Combine(dir, "mods"));
            File.WriteAllText(Path.Combine(dir, "demo.exe"), "test");
            return LauncherInstalledBuilds.Record(new InstalledBuild
            {
                Directory = dir, FileName = "demo.exe", SizeBytes = 4, Version = version, Repo = repo, BuildId = "default",
                InstalledAt = "2026-03-01"
            });
        }

        var old = Build("one");
        var next = Build("two");
        var third = Build("three");
        var other = Build("unrelated", "other/demo");
        WorkshopInstalledRecord Add(string id, bool enabled, params string[] deps)
        {
            var rec = new WorkshopInstalledRecord
            {
                Id = id, Kind = "mod", InstalledPath = old.Directory, TargetVersion = old.Version, TargetBuildId = old.BuildId,
                TargetRepo = old.Repo, Enabled = enabled, Dependencies = [.. deps], Version = "1", InstalledAt = old.InstalledAt,
                Files = [$"mods/{id}.dll", $"mods/{id}.dat"], DisabledFiles = enabled ? [] : [$"mods/{id}.dll.disabled"]
            };
            foreach (string rel in rec.Files)
            {
                string file = Path.Combine(old.Directory, rel + (rec.DisabledFiles.Contains(rel + ".disabled") ? ".disabled" : ""));
                File.WriteAllText(file, rel);
                rec.FileHashes.Add(rel, LauncherWorkshopStore.ComputeFileSha256(file));
            }
            reg.Upsert(rec);
            return rec;
        }

        try
        {
            var host = Add("host", true);
            var child = Add("leaf", true, "host");
            var disabled = Add("off", false);
            ModMigrationSummary Migrate(InstalledBuild target, params string[] ids) =>
                LauncherWorkshopStore.MigrateModsOnRepoUpgrade(target, reg, _ => null, ids.ToHashSet());
            Require(Migrate(next).MigratedCount == 0, "empty selection");
            Require(Migrate(next, "leaf").SkippedCount == 1, "missing prerequisite was ignored");
            Require(Migrate(next, "leaf", "host", "off").MigratedCount == 3 && reg.Load().Count == 6, "source ownership lost");
            var dest = reg.FindForTarget("mod", "off", old.Repo, next.Directory)!;
            Require(!dest.Enabled && LauncherWorkshopStore.GetModHealth(dest, true) == ModHealth.Ready, "disabled migration");
            foreach (var rec in new[] { host, child, disabled }) reg.RemoveRecord(rec);
            File.Copy(Path.Combine(old.Directory, "mods/host.dll"), Path.Combine(other.Directory, "mods/host.dll"));
            File.Copy(Path.Combine(old.Directory, "mods/host.dat"), Path.Combine(other.Directory, "mods/host.dat"));
            File.WriteAllText(Path.Combine(third.Directory, "mods/host.dll"), "mods/host.dll");
            File.WriteAllText(Path.Combine(third.Directory, "mods/host.dat"), "edited");
            File.Delete(Path.Combine(next.Directory, "mods/host.dll"));
            File.Delete(Path.Combine(next.Directory, "mods/host.dat"));
            File.Delete(Path.Combine(next.Directory, "mods/off.dll.disabled"));
            Require(LauncherWorkshopStore.RecoverModRecords(reg) == 3 && reg.Load().Count == 6 &&
                LauncherWorkshopStore.RecoverModRecords(reg) == 0 && File.Exists(ledger + ".pre-recovery.bak"),
                "missing or overbroad recovery");
            Require(Migrate(next, "host").MigratedCount == 1 &&
                LauncherWorkshopStore.GetModHealth(dest) == ModHealth.Missing, "recreated target or unselected repair");
            Require(!LauncherWorkshopStore.RepairMod(dest, "en", reg, _ => "demo.exe").Ok &&
                LauncherWorkshopStore.RepairMod(dest, "en", reg, _ => null).Ok &&
                File.Exists(Path.Combine(next.Directory, "mods/off.dll.disabled")), "locked or partial repair");
            string collision = Path.Combine(third.Directory, "mods/host.dat");
            Require(Migrate(third, "host").MigratedCount == 0 && File.ReadAllText(collision) == "edited", "conflict overwritten");
            string changed = Path.Combine(next.Directory, "mods/off.dat");
            File.WriteAllText(changed, "custom");
            Require(LauncherWorkshopStore.GetModHealth(dest, true) == ModHealth.Conflict &&
                !LauncherWorkshopStore.RepairMod(dest, "en", reg, _ => null).Ok, "modified file was not protected");
            Require(!LauncherWorkshopStore.ChangeMods([host, dest], null, [child], reg, d =>
                d == next.Directory ? "running" : null).Ok && reg.Load().Count == 6, "partial removal despite process lock");
            Require(LauncherWorkshopStore.ChangeMods([host, child, dest], null, [], reg, _ => null).Ok &&
                File.ReadAllText(changed) == "custom" && reg.Load().Count == 3 &&
                File.Exists(Path.Combine(next.Directory, "mods/leaf.dll")), "batch removal crossed builds or deleted user file");
            Require(LauncherWorkshopStore.ForgetDeletedBuilds(old.Repo, old.Version, [old.Directory], reg) == 0,
                "retained build lost ownership");
            Directory.Delete(old.Directory, recursive: true);
            Require(LauncherWorkshopStore.ForgetDeletedBuilds(old.Repo, old.Version, [old.Directory], reg) == 0,
                "still registered build lost ownership");
            LauncherInstalledBuilds.Forget(old.Repo, old.Version, old.BuildId);
            Require(LauncherWorkshopStore.ForgetDeletedBuilds(old.Repo, old.Version, [old.Directory], reg) == 1 &&
                reg.Load().All(r => r.InstalledPath == next.Directory), "deleted build left stale records");
            File.WriteAllText(ledger, "{bad");
            Require(LauncherWorkshopStore.RecoverModRecords(reg) == 0 && File.ReadAllText(ledger) == "{bad", "corrupt ledger overwritten");
        }
        finally
        {
            foreach (var build in new[] { old, next, third, other })
                LauncherInstalledBuilds.Forget(build.Repo, build.Version, build.BuildId);
        }
    }
}
