using System.Security.Cryptography;
using LauncherVI;
using LauncherVI.Engine;

internal static class WorkshopDependencyChecks
{
    internal static void Run(string testRoot)
    {
        static void Require(bool value, string reason)
        {
            if (!value) throw new InvalidOperationException(reason);
        }
        const string core = "community.vise", luau = "community.vise-luau", leaf = "community.no-honor";
        string dir = Path.Combine(testRoot, "dependency-checks");
        var reg = new LauncherWorkshopRegistry(Path.Combine(dir, "records.json"));
        WorkshopInstalledRecord Install(string name, string file, string build = "a", List<string>? dependencies = null)
        {
            string root = Path.Combine(dir, build);
            string path = Path.Combine(root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
            var record = new WorkshopInstalledRecord
            {
                Id = name, Kind = "mod", TargetRepo = "test/runner", TargetBuildId = build, TargetVersion = "v1",
                InstalledPath = root, InstallLayout = file.StartsWith("plugins/") || file.StartsWith("scripts/")
                    ? "vise-plugins" : "mods-dir", Files = [file], Dependencies = dependencies,
                FileHashes = new() { [file] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) },
                Version = "1.0", InstalledAt = "1", Enabled = true
            };
            reg.Upsert(record);
            return record;
        }
        WorkshopInstalledRecord Get(string name, string build = "a") => reg.Load().Single(r => r.Id == name && r.TargetBuildId == build);
        WorkshopOperationResult Toggle(string name, bool enable, IReadOnlyList<WorkshopInstalledRecord>? approved = null) =>
            LauncherWorkshopStore.SetModEnabled(Get(name), enable, reg, _ => null, approvedDependents: approved);
        foreach (var key in new[] { "a", "b" })
        {
            Install(core, "vise_core.dll", key);
            Install(luau, "plugins/vise-luau.asi", key);
            Install(leaf, "scripts/no_honor.luau", key);
            Install("other", "mods/other.dll", key, [leaf]);
        }

        string Snapshot() => string.Join("|", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order()
            .Select(f => f + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))));
        string prior = Snapshot();
        var affected = LauncherWorkshopStore.AffectedMods([Get(luau)], reg);
        Require(affected.Count == 2 && affected.All(r => r.TargetBuildId == "a"), "transitive or cross-build impact");
        Require(!Toggle(luau, false).Ok && !LauncherWorkshopStore.UninstallModRecord(Get(luau), reg, _ => null).Ok &&
            !LauncherWorkshopStore.UninstallExtension("mod", luau, reg, runningProcessChecker: _ => null).Ok &&
            !LauncherWorkshopStore.SyncModAcrossReposAsync(
                LauncherWorkshopCatalogParser.ParseExtensionsJson("""{"items":[{"kind":"mod","id":"community.vise-luau","version":"1.0","packageMode":"mod-package"}]}""").Items.Single(),
                [], [Get(luau)], null, default, reg, runningProcessChecker: _ => null).GetAwaiter().GetResult().Ok &&
            Snapshot() == prior, "cancel or unconfirmed removal changed files");
        var extra = Install("new", "mods/new.dll", dependencies: [luau]);
        Require(!Toggle(luau, false, affected).Ok && Get(leaf).Enabled, "stale approval");
        Require(LauncherWorkshopStore.UninstallModRecord(extra, reg, _ => null).Ok, "remove extra");
        string blocked = Path.Combine(dir, "a", "plugins/vise-luau.asi.disabled");
        File.WriteAllText(blocked, "mine");
        Require(!Toggle(luau, false, affected).Ok && Get(leaf).Enabled && Get("other").Enabled &&
            File.ReadAllText(blocked) == "mine", "failed parent did not roll back child");
        File.Delete(blocked);
        Require(Toggle(luau, false, affected).Ok && !Get(leaf).Enabled && !Get("other").Enabled && Get(leaf, "b").Enabled &&
            !Toggle(leaf, true).Ok && !Toggle("other", true).Ok, "disabled prerequisite bypass");
        Require(LauncherWorkshopStore.ChangeMods([Get("other"), Get(leaf), Get(luau)], true, [], reg, _ => null).Ok &&
            Get("other").Enabled, "batch topological enable");
        var approval = LauncherWorkshopStore.AffectedMods([Get(core)], reg);
        Require(approval.Count == 3 && LauncherWorkshopStore.UninstallModRecord(Get(core), reg, _ => null, approvedDependents: approval).Ok &&
            !Get(luau).Enabled && !Get(leaf).Enabled && !Get("other").Enabled && Get(luau,"b").Enabled &&
            !Toggle(luau,true).Ok && File.Exists(Path.Combine(dir,"a","scripts/no_honor.luau.disabled")), "uninstall cascade");
        Install("host", "mods/host.dll");
        Install("legacy", "mods/legacy.dll");
        var catalog = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"kind":"mod","id":"legacy","version":"1.0","packageMode":"mod-package","dependencies":["host"]}]}
            """).Items;
        // A reader can still show known rows from a newer schema, but must never rewrite it.
        var legacy = Get("legacy");
        string ledger = Path.Combine(dir, "records.json");
        string currentLedger = File.ReadAllText(ledger);
        var futureLedger = System.Text.Json.Nodes.JsonNode.Parse(currentLedger)!;
        futureLedger["schemaVersion"] = LauncherWorkshopRegistry.CurrentSchemaVersion + 1;
        futureLedger["futureField"] = "preserve";
        File.WriteAllText(ledger, futureLedger.ToJsonString());
        string futureSnapshot = Snapshot();
        reg.UpgradeDependencies(catalog);
        Require(Snapshot() == futureSnapshot, "dependency backfill overwrote a newer registry");
        Require(!LauncherWorkshopStore.SetModEnabled(legacy, false, reg, _ => null).Ok &&
            Snapshot() == futureSnapshot, "toggle rewrote a newer registry or moved its files");
        Require(!LauncherWorkshopStore.UninstallModRecord(legacy, reg, _ => null).Ok &&
            Snapshot() == futureSnapshot, "uninstall rewrote a newer registry or removed files");

        // Simulate another launcher replacing the ledger after the first check, before the write.
        void CheckChangedDuringToggle(bool enable)
        {
            var selected = Get("legacy");
            string before = File.ReadAllText(ledger);
            var next = System.Text.Json.Nodes.JsonNode.Parse(before)!;
            next["schemaVersion"] = LauncherWorkshopRegistry.CurrentSchemaVersion + 1;
            string? replaced = null;
            var result = LauncherWorkshopStore.SetModEnabled(selected, enable, reg, _ =>
            {
                File.WriteAllText(ledger, next.ToJsonString());
                replaced = Snapshot();
                return null;
            });
            Require(!result.Ok && !result.ProcessLocked && selected.Enabled != enable && Snapshot() == replaced,
                "late registry change was overwritten, reported as a process lock or left moved files");
            File.WriteAllText(ledger, before);
        }
        File.WriteAllText(ledger, currentLedger);
        CheckChangedDuringToggle(false);
        File.WriteAllText(ledger, futureLedger.ToJsonString());
        foreach (Action write in new Action[] {
            () => reg.Upsert(legacy), () => reg.ReplaceRecord(legacy, legacy), () => reg.RemoveRecord(legacy),
            () => reg.Remove("mod", legacy.Id), () => reg.RemoveForTarget("mod", legacy.Id, legacy.TargetRepo, legacy.InstalledPath),
            () => reg.Save([legacy]) })
        {
            try { write(); throw new InvalidOperationException("write accepted a newer registry"); }
            catch (System.Text.Json.JsonException) { }
            Require(Snapshot() == futureSnapshot, "registry mutation lost unknown fields");
        }
        futureLedger["schemaVersion"] = "unknown";
        File.WriteAllText(ledger, futureLedger.ToJsonString());
        reg.UpgradeDependencies(catalog);
        Require(File.ReadAllText(ledger) == futureLedger.ToJsonString(), "invalid registry schema was rewritten");
        File.WriteAllText(ledger, currentLedger);

        reg.UpgradeDependencies(catalog);
        Require(Get("legacy").Dependencies?.SequenceEqual(["host"]) == true && !Toggle("host", false).Ok, "catalog backfill");
        Require(Toggle("legacy", false).Ok, "disable child before testing missing data");
        CheckChangedDuringToggle(true);
        var host = Get("host");
        host.Files.Add("mods/host.dat");
        reg.Upsert(host);
        string missingSnapshot = Snapshot();
        var incomplete = Toggle("legacy", true);
        Require(!incomplete.Ok && incomplete.Message.Contains("host") && incomplete.Message.Contains("修复") &&
            Snapshot() == missingSnapshot,
            "a surviving DLL masked missing prerequisite data");
        File.WriteAllText(Path.Combine(host.InstalledPath, "mods", "host.dat"), "restored");
        Require(Toggle("legacy", true).Ok, "restoring prerequisite data should permit enabling child");
        var cycle1 = Install("cycle-a", "mods/cycle1.dll", dependencies: ["cycle-b"]);
        Install("cycle-b", "mods/cycle2.dll", dependencies: ["cycle-a"]);
        Require(!Toggle("cycle-a", false, LauncherWorkshopStore.AffectedMods([cycle1], reg)).Ok, "cycle");
        Require(reg.Load().Where(r => r.TargetBuildId == "b").All(r => r.Enabled), "other build changed");

        // Optional components are read-only. Never create a Workshop record or toggle their files.
        var runtime = Get(core, "b");
        var loader = Get(luau, "b");
        string entry = Path.Combine(runtime.InstalledPath, "scripts", "vi_emotes.luau");
        File.WriteAllText(entry, "fixture");
        var manifest = new InstalledExtraManifest { Target = runtime.InstalledPath,
            Files = [new InstalledExtraFile { RelativePath = "scripts/vi_emotes.luau", SizeBytes = 7 }] };
        var build = new InstalledBuild { Repo = runtime.TargetRepo, Version = runtime.TargetVersion, BuildId = "b",
            Directory = runtime.InstalledPath, FileName = "game.exe", Extras = new() { ["vi-emotes"] = manifest } };
        LauncherInstalledBuilds.Record(build);
        try
        {
            var approved = LauncherWorkshopStore.AffectedMods([runtime], reg);
            string unchanged = Snapshot();
            var denied = LauncherWorkshopStore.UninstallModRecord(loader, reg, _ => null, "en", approved);
            Require(!denied.Ok && denied.Message.Contains("vi_emotes.luau") &&
                !LauncherWorkshopStore.SetModEnabled(runtime, false, reg, _ => null, "ja", approved).Ok &&
                Snapshot() == unchanged && LauncherWorkshopStore.BlockingExtra([Get(luau)], "en") is null &&
                !reg.Load().Any(r => r.Id == "vi-emotes"), "extra removal, registration or cross-build leak");
            File.Move(entry, entry + ".disabled");
            Require(LauncherWorkshopStore.BlockingExtra([loader], "en") is null, "disabled extra still active");
            File.Move(entry + ".disabled", entry);
            manifest.Files[0].RelativePath = "scripts/../scripts/vi_emotes.luau";
            LauncherInstalledBuilds.Record(build);
            Require(LauncherWorkshopStore.BlockingExtra([loader], "en") is null, "unsafe extra path");
            manifest.Target = Path.Combine(dir, "a");
            manifest.Files[0].RelativePath = "scripts/vi_emotes.luau";
            File.WriteAllText(Path.Combine(manifest.Target, "scripts", "vi_emotes.luau"), "fixture");
            LauncherInstalledBuilds.Record(build);
            Require(LauncherWorkshopStore.BlockingExtra([loader], "en") is null, "outside target");
        }
        finally { LauncherInstalledBuilds.Forget(build.Repo, build.Version, build.BuildId); }
    }
}
