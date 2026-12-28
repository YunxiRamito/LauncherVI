using System.IO.Compression;
using LauncherVI;

internal static class WorkshopAlphaReadinessChecks
{
    internal static void AddManualLuau(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "plugins"));
        File.WriteAllText(Path.Combine(root, "plugins/vise-luau.asi"), "manual fixture");
    }

    internal static void Run(string testRoot)
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        string dir = Directory.CreateDirectory(Path.Combine(testRoot, "entry-checks")).FullName;
        string ledger = Path.Combine(dir, "installed.json");
        var registry = new LauncherWorkshopRegistry(ledger);
        var build = new ModTargetBuild("demo/script", "v1", "default", dir, "game.exe");
        string loader = Directory.CreateDirectory(Path.Combine(dir, "bin/vise")).FullName;
        string PathOf(string file) => Path.Combine(loader, file);
        File.WriteAllText(PathOf("vise_core.dll"), "core");
        ModBatchOperationResult Import(params string[] files)
        {
            var zip = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                foreach (string file in files)
                {
                    using var writer = new StreamWriter(archive.CreateEntry(file).Open());
                    writer.Write("fixture");
                }
            return LauncherWorkshopStore.ImportLocalModToRepos(zip, [build], registry: registry,
                runningProcessChecker: _ => null);
        }
        WorkshopInstalledRecord Find(string file) =>
            registry.Load().Single(r => r.Files.Contains("bin/vise/" + file));
        WorkshopOperationResult Remove(WorkshopInstalledRecord mod) =>
            LauncherWorkshopStore.UninstallModRecord(mod, registry, _ => null);
        WorkshopOperationResult Toggle(WorkshopInstalledRecord mod, bool enable,
            IReadOnlyList<WorkshopInstalledRecord>? approved = null) =>
            LauncherWorkshopStore.SetModEnabled(mod, enable, registry, _ => null, approvedDependents: approved);

        const string plugin = "plugins/demo.asi", script = "scripts/demo.luau", luau = "plugins/vise-luau.asi";
        string entry = PathOf(plugin), disabled = entry + ".disabled";
        Require(Import(plugin, "scripts/lib/companion.luau").Ok, "ASI package unexpectedly required Luau");
        void Protected(string file)
        {
            var snapshot = File.ReadAllBytes(ledger);
            var result = Remove(Find(plugin));
            Require(!result.Ok && result.Message.Contains("demo.asi") && File.Exists(file) &&
                File.Exists(PathOf("scripts/lib/companion.luau") + (Find(plugin).Enabled ? "" : ".disabled")) &&
                snapshot.SequenceEqual(File.ReadAllBytes(ledger)), "entry conflict changed files or ledger");
        }
        File.WriteAllText(entry, "changed");
        Protected(entry);
        Require(File.ReadAllText(entry) == "changed", "foreign file overwritten");
        File.WriteAllText(entry, "fixture");
        File.Move(entry, disabled);
        Protected(disabled);
        File.Copy(disabled, entry);
        Protected(entry);
        File.Delete(disabled);
        string renamed = PathOf("plugins/renamed.asi");
        File.Move(entry, renamed);
        Protected(renamed);
        File.Move(renamed, entry);
        Require(Toggle(Find(plugin), false).Ok, "disable failed");
        File.Move(disabled, entry);
        Protected(entry);
        File.Move(entry, disabled);
        Require(Remove(Find(plugin)).Ok && !File.Exists(disabled) && registry.Load().Count == 0,
            "corrected entry could not be removed");

        AddManualLuau(dir); // Wrong VISE prefix.
        var missing = Import(script);
        Require(!missing.Ok && missing.Summary.Contains("VISE Luau") && !File.Exists(PathOf(script)),
            "accepted loader outside the core folder");
        AddManualLuau(loader);
        File.Copy(PathOf(luau), PathOf(luau) + ".disabled");
        Require(!Import(script).Ok, "ambiguous loader accepted");
        File.Delete(PathOf(luau) + ".disabled");
        Require(Import(script).Ok && Find(script).Dependencies!.Contains("community.vise-luau"),
            "manual Luau or persisted script dependency missing");
        Require(Remove(Find(script)).Ok && File.Exists(PathOf(luau)), "removed the manual loader");
        File.Delete(PathOf(luau));

        Require(Import(luau).Ok && Import(script).Ok, "local loader or script import failed");
        var local = Find(script);
        local.Dependencies = []; // An older local import.
        registry.Upsert(local);
        var affected = LauncherWorkshopStore.AffectedMods([Find(luau)], registry);
        Require(affected.Single().Id == local.Id && !Toggle(Find(luau), false).Ok &&
            Toggle(Find(luau), false, affected).Ok && !Find(script).Enabled &&
            !Toggle(Find(script), true).Ok && !Import("scripts/new.luau").Ok,
            "disabled Luau loader did not protect local scripts");
        Require(Toggle(Find(luau), true).Ok && Toggle(Find(script), true).Ok, "re-enable after restoring loader");
        Require(Remove(Find(script)).Ok && Remove(Find(luau)).Ok, "local cleanup failed");

        Require(Import(luau).Ok && Import(script).Ok, "legacy setup failed");
        var records = registry.Load();
        foreach (var record in records)
        {
            record.SourceType = "workshop";
            record.Dependencies = null;
            record.Id = record.Files.Any(f => f.EndsWith(".asi")) ? "community.vise-luau" : "community.leonida-patrol";
        }
        registry.Save(records);
        Require(LauncherWorkshopStore.AffectedMods([Find(luau)], registry).Single().Id == "community.leonida-patrol" &&
            !Remove(Find(luau)).Ok && Find(script).Enabled, "legacy Leonida Patrol dependency lost");
    }
}
