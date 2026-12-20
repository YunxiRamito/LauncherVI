using LauncherVI;
using LauncherVI.Engine;

internal static class XboxTriggerChecks
{
    // Run with --xbox-trigger <fixtures>. The official archive and stock DLLs are never executed.
    internal static void Run(string root, string fixtures)
    {
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
        var (items, _, _) = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"id":"community.larp-xbox-trigger","kind":"mod","version":"1.0.1",
             "packageMode":"mod-package","installLayout":"proxy-root","proxyFiles":["SDL3.dll"],
             "package":{"url":"workshop/xbox.zip","sizeBytes":1216841,
             "sha256":"42c7162f31f56bd760d7c1eeda2a30f2da5331f086f3deffc5a828d84dc615c1"}}]}
            """);
        var item = items.Single();
        var reg = new LauncherWorkshopRegistry(Path.Combine(root, "xbox.json"));
        using var http = new HttpClient(new MockZipHandler(() => File.ReadAllBytes(Path.Combine(fixtures, "xbox.zip"))));
        ModBatchOperationResult Install(ModTargetBuild target, WorkshopItem? other = null, LauncherWorkshopRegistry? registry = null) =>
            LauncherWorkshopStore.SyncModAcrossReposAsync(other ?? item, [target], [], null, default, registry ?? reg, http, _ => null)
                .GetAwaiter().GetResult();
        foreach (var (repo, exe, file) in new[] {
            ("skuza-oss/VODKA","Vodka.exe","vodka.dat"), ("gamingwithhomie/Larp","larp.exe","larp.dat"),
            ("IceBoerg00/Larp-AMD","larp.exe","vodka.dat"), ("recklessfish/CNF-Larp","larp.exe","vodka.dat"),
            ("larpcity/larpcity-neo","larp.exe","neo.dat") })
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, repo)).FullName;
            var build = new ModTargetBuild(repo, "v1", "default", dir, exe);
            File.WriteAllText(Path.Combine(dir, exe), "fixture");
            string sdl = Path.Combine(dir, "sdl3.dll");
            string backup = sdl + ".launchervi-original";
            string disabled = sdl + ".disabled";
            byte[] stock = File.ReadAllBytes(Path.Combine(fixtures, file));
            bool Original(string path) => File.ReadAllBytes(path).SequenceEqual(stock);
            File.WriteAllText(sdl, "unknown");
            Require(!Install(build).Ok && File.ReadAllText(sdl) == "unknown", "overwrote unknown DLL");
            File.WriteAllBytes(sdl, stock);
            File.WriteAllText(disabled, "other");
            Require(!Install(build).Ok && Original(sdl) && File.ReadAllText(disabled) == "other", "occupied disabled slot");
            File.Delete(disabled);
            Require(LauncherWorkshopStore.CanInstallXboxTrigger(build), repo + " stock rejected");
            Require(!Install(build with { Repo = "other/repo" }).Ok && !Install(build, item with { Version = "1.0.2" }).Ok
                && Original(sdl), "unsupported repo or package version");
            var badRegistry = new LauncherWorkshopRegistry(Path.Combine(dir, exe, "invalid.json"));
            Require(!Install(build, registry: badRegistry).Ok && Original(sdl) && !File.Exists(backup), "save failure rollback");
            var installed = Install(build);
            Require(installed.Ok && Original(backup) && !Original(sdl), repo + " install " + installed.Summary);
            var record = reg.FindForTarget("mod", item.Id, repo, dir)!;
            Require(!Install(build, item with { Id = "community.other" }).Ok && Original(backup) && reg.Load().Count == 1,
                "different Mod adopted the same proxy");
            Require(Install(build).Ok && Original(backup), "reinstall");
            File.WriteAllText(backup, "changed");
            Require(!LauncherWorkshopStore.UninstallModRecord(record, reg, _ => null).Ok &&
                File.ReadAllText(backup) == "changed", "modified backup");
            File.WriteAllBytes(backup, stock);
            Require(LauncherWorkshopStore.SetModEnabled(record, false, reg, _ => null).Ok && Original(sdl) &&
                File.Exists(disabled) && !File.Exists(backup), "disable");
            Require(Install(build).Ok && Original(sdl) && File.Exists(disabled), "disabled reinstall");
            if (repo == "gamingwithhomie/Larp")
            {
                string next = Directory.CreateDirectory(dir + "-next").FullName;
                string nextDll = Path.Combine(next, "SDL3.dll");
                File.WriteAllText(Path.Combine(next, exe), "fixture");
                var upgraded = new InstalledBuild { Repo = repo, Version = "v2", BuildId = "default", Directory = next, FileName = exe };
                File.WriteAllText(nextDll, "other");
                Require(LauncherWorkshopStore.MigrateModsOnRepoUpgrade(upgraded, reg, _ => null).SkippedCount == 1 &&
                    File.ReadAllText(nextDll) == "other" && Original(sdl), "migration conflict");
                byte[] otherStock = File.ReadAllBytes(Path.Combine(fixtures, "vodka.dat"));
                File.WriteAllBytes(nextDll, otherStock);
                Require(LauncherWorkshopStore.MigrateModsOnRepoUpgrade(upgraded, reg, _ => null).MigratedCount == 1 &&
                    File.Exists(nextDll + ".disabled") && File.ReadAllBytes(nextDll).SequenceEqual(otherStock), "disabled migration");
                var migrated = reg.FindForTarget("mod", item.Id, repo, next)!;
                Require(!migrated.Enabled && LauncherWorkshopStore.UninstallModRecord(migrated, reg, _ => null).Ok &&
                    !File.Exists(nextDll + ".disabled") && File.ReadAllBytes(nextDll).SequenceEqual(otherStock) &&
                    Original(sdl) && File.Exists(disabled), "disabled uninstall affected source or stock");
            }
            Require(LauncherWorkshopStore.SetModEnabled(record, true, reg, _ => null).Ok && Original(backup) &&
                !File.Exists(disabled), "enable");
            byte[] trigger = File.ReadAllBytes(sdl);
            File.WriteAllText(sdl, "foreign");
            Require(!LauncherWorkshopStore.SetModEnabled(record, false, reg, _ => null).Ok &&
                File.ReadAllText(sdl) == "foreign" && Original(backup), "disabled a modified proxy");
            File.WriteAllBytes(sdl, trigger);
            Require(LauncherWorkshopStore.UninstallModRecord(record, reg, _ => null).Ok && Original(sdl) &&
                !File.Exists(backup) && !File.Exists(disabled) && reg.Load().Count == 0, "uninstall");
        }
    }
}
