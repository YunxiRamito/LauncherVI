using LauncherVI;
using LauncherVI.Engine;
using static LauncherVI.LauncherWorkshopStore;

internal static class LegacyExtraChecks
{
    internal static void Run(string root)
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }
        const string vodka = "skuza-oss/vodka", lmb = "larp-more-better/larp-more-better";
        Require(!LauncherVersionRequirement.Allows("1.0.3.1", new Version(1, 0, 3, 0)) &&
            LauncherVersionRequirement.Allows("1.0.3.1", new Version(1, 0, 3, 1)), "four-part release gate");
        const string script = "scripts/vi_emotes.luau", plugin = "plugins/vi-emotes-pose.asi";
        string dir = Directory.CreateDirectory(Path.Combine(root, "legacy-emotes")).FullName;
        var target = new ModTargetBuild(vodka, "0.8.1.1", "fixture", dir, "vodka.exe");
        Require(SupportsWorkshopBuild(EmotesId, target) && !SupportsWorkshopBuild(EmotesId, target with { Version = "0.7.5.1" })
            && SupportsWorkshopBuild(EmotesId, target with { Repo = lmb, Version = "0.7.0-hotfix2" })
            && !SupportsWorkshopBuild(EmotesId, target with { Repo = lmb, Version = "0.6.0" })
            && !SupportsWorkshopBuild(EmotesId, target with { Repo = "other/repo" }), "version range");
        Require(EmotesFiles.Value.Count == 495 && EmotesFiles.Value.ContainsKey(script) &&
            !EmotesFiles.Value.ContainsKey("plugins/vi-emotes-pose.ini"), "vendor inventory");
        var inventory = new Dictionary<string, LegacyFile>(StringComparer.OrdinalIgnoreCase);
        var extra = new InstalledExtraManifest { SourceSha256 = EmotesArchive, Target = dir };
        foreach (string rel in new[] { script, plugin, "scripts/lib/test.luau", "scripts/vi_emotes/ui/icon.png" })
        {
            string file = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, rel);
            inventory.Add(rel, new(new FileInfo(file).Length, ComputeFileSha256(file)));
            extra.Files.Add(new() { RelativePath = rel.Replace('/', '\\'), SizeBytes = inventory[rel].Size });
        }
        File.WriteAllText(Path.Combine(dir, target.FileName), "exe");
        var build = new InstalledBuild { Directory = dir, Repo = vodka, Version = target.Version, FileName = target.FileName,
            SizeBytes = 3, BuildId = target.BuildId, Extras = new() { [EmotesExtra] = extra, ["other"] = new() } };
        var ledger = Path.Combine(dir, "ledger.json");
        var registry = new LauncherWorkshopRegistry(ledger);
        void Transfer() => registry.AdoptLegacyExtras(() => inventory);
        try
        {
            LauncherInstalledBuilds.Record(build);
            Require(LegacyExtraPending(EmotesId, target), "pending extra missed");
            File.WriteAllText(ledger, "{");
            Transfer();
            Require(File.ReadAllText(ledger) == "{" && LegacyExtraPending(EmotesId, target), "corrupt ledger touched");
            File.Delete(ledger);
            registry.AdoptLegacyExtras();
            Require(!registry.Load().Any() && LegacyExtraPending(EmotesId, target), "partial inventory claimed");
            var source = Path.Combine(dir, script);
            File.WriteAllText(source, script.ToUpperInvariant());
            Transfer();
            Require(!registry.Load().Any(), "modified script claimed");
            File.WriteAllText(source, script);
            File.Move(source, source + DisabledSuffix);
            Transfer();
            Require(!registry.Load().Any(), "mixed toggle state claimed");
            foreach (var rel in new[] { plugin, "scripts/lib/test.luau" })
                File.Move(Path.Combine(dir, rel), Path.Combine(dir, rel + DisabledSuffix));
            registry.Upsert(new() { Kind = "mod", Id = "other", InstalledPath = dir, Files = [plugin] });
            Transfer();
            Require(registry.Load().Count == 1 && LegacyExtraPending(EmotesId, target), "foreign owner displaced");
            registry.Remove("mod", "other");
            Transfer();
            var owned = registry.Load().Single();
            Require(!owned.Enabled && owned.DisabledFiles.Count == 3 && owned.Files.Count == inventory.Count &&
                owned.Dependencies?.Count == 2 && ModMenu.Resolve([owned]) != null, "disabled migration or menu");
            Require(!LegacyExtraPending(EmotesId, target) && LauncherInstalledBuilds.Load().Single(b =>
                b.BuildId == target.BuildId).Extras!.ContainsKey("other"), "wrong extra retired");
            LauncherInstalledBuilds.Record(build); // simulate interruption between the two atomic writes
            Transfer();
            Transfer();
            Require(!LegacyExtraPending(EmotesId, target) && registry.Load().Count == 1, "interrupted transfer not resumed");
        }
        finally { LauncherInstalledBuilds.Forget(build.Repo, build.Version, build.BuildId); }
    }
}
