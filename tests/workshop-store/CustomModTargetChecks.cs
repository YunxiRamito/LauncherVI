using System.IO.Compression;
using System.Security.Cryptography;
using LauncherVI;
using LauncherVI.Engine;
using Store = LauncherVI.LauncherWorkshopStore;

internal static class CustomModTargetChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "custom-port")).FullName;
        string exe = Path.Combine(dir, "port.exe");
        File.WriteAllText(exe, "fixture");
        string otherDir = Directory.CreateDirectory(Path.Combine(root, "custom-other")).FullName;
        string otherExe = Path.Combine(otherDir, "port.exe");
        string sibling = Path.Combine(dir, "another.exe");
        File.WriteAllText(otherExe, "fixture");
        File.WriteAllText(sibling, "fixture");

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            using var entry = zip.CreateEntry("mods/custom.dll").Open();
            entry.Write("test mod"u8);
        }
        byte[] data = stream.ToArray();
        using var client = new HttpClient(new MockZipHandler(() => data));
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson("""
            {"items":[{"kind":"mod","id":"community.custom","version":"1","packageMode":"mod-package",
              "installLayout":"mods-dir","package":{"url":"workshop/mods/custom.zip"}}]}
            """).Items.Single() with
        {
            PackageSha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), SizeBytes = data.Length
        };
        var registry = new LauncherWorkshopRegistry(Path.Combine(root, "custom-installed.json"));
        ModTargetBuild Selected() => Store.LoadManualModTargets().Single(t => t.Repo == "@local");
        ModBatchOperationResult Install(WorkshopItem package, ModTargetBuild target) =>
            Store.SyncModAcrossReposAsync(package, [target], [], null, default, registry, client, _ => null, "en")
                .GetAwaiter().GetResult();
        var originalLock = Store.AcquireRepoWriteLock;
        string originalExe = Store.CustomModExecutable;
        var downloads = Store.LoadDeployedBuilds();
        Action? beforeGrant = null;
        try
        {
            Store.AcquireRepoWriteLock = (_, _) =>
            {
                beforeGrant?.Invoke();
                return Task.FromResult<IDisposable>(new MemoryStream());
            };
            foreach (string invalid in new[] { "", "port.exe", Path.Combine(dir, "missing.exe"), Path.Combine(dir, "run.cmd") })
            {
                Store.CustomModExecutable = invalid;
                Require(Store.CustomModBuild() == null, "invalid custom executable accepted");
            }
            Store.CustomModExecutable = exe;
            Require(Store.LoadManualModTargets().Any(t => t.Repo == "@local" && t.Directory == dir),
                "saved custom EXE missing from manual workshop targets");
            var first = Selected();
            Require(Store.CustomModBuild()?.BuildId == first.BuildId && Store.LoadDeployedBuilds().SequenceEqual(downloads),
                "manual target identity or downloaded builds changed");
            foreach (string layout in new[] { "proxy-root", "vise-plugins", "appdata-mods" })
            {
                var special = item with { InstallLayout = layout };
                Require(!Store.SupportsCustomMod(special) && !Install(special, first).Ok, "allowed " + layout);
            }

            // The EXE can be replaced after the download but before the write lease is granted.
            beforeGrant = () => File.AppendAllText(exe, "-updated");
            var stale = Install(item, first);
            beforeGrant = null;
            Require(!stale.Ok && first != Selected() && first.BuildId == Selected().BuildId &&
                !Directory.Exists(Path.Combine(dir, "mods")) && registry.Load().Count == 0,
                "replaced EXE accepted a pending plan or lost its stable identity");

            foreach (bool loader in new[] { false, true })
            {
                var package = item with { InstallLayout = loader ? "auto-larp" : "mods-dir" };
                string relative = loader ? "DLL_Loader/dlls/custom.dll" : "mods/custom.dll";
                string file = Path.Combine(dir, relative);
                if (loader) Directory.CreateDirectory(Path.Combine(dir, "DLL_Loader"));
                var target = Selected();
                var preview = Store.PreviewModFilesAsync(package, [target], "en", default, client)
                    .GetAwaiter().GetResult().Single();
                Require(preview.Root == dir && preview.Added.SequenceEqual([relative]) && !File.Exists(file),
                    "incorrect or destructive preview: " + relative);
                var result = Install(package, target);
                Require(result.Ok && File.ReadAllText(file) == "test mod", "install: " + result.Summary);
                var installed = registry.Load().Single();
                Require(!Store.InspectModInstalls(item with { Version = "2" }, [installed]).HasUpdate,
                    "manual target advertised an automatic update");
                Require(Store.MatchesTargetBuild(installed, target) && installed.Files.SequenceEqual([relative]),
                    "wrong custom record identity or payload");

                foreach (string changed in new[] { otherExe, sibling })
                {
                    Store.CustomModExecutable = changed;
                    var tracked = registry.Load();
                    Require(Store.VisibleModRecords(tracked).Count == 0, "old EXE still shown as active");
                    if (changed == sibling && !loader)
                    {
                        var sharedFolder = (Path.Combine(dir, "mods"), Store.CustomModBuild());
                        Require(LauncherLocalMods.DiscoverInstalled([sharedFolder], tracked, true).Count == 0,
                            "a sibling EXE's managed DLL must not appear as a loose file");
                    }
                    Require(!Store.MatchesTargetBuild(installed, Selected()) && !Install(package, target).Ok &&
                        !Store.SetModEnabled(installed, false, registry, _ => null).Ok &&
                        !Store.UninstallModRecord(installed, registry, _ => null).Ok && registry.Load().Single().Enabled &&
                        File.ReadAllText(file) == "test mod" && !File.Exists(Path.Combine(otherDir, relative)),
                        "changed selection accepted an old target or modified its files: " + changed);
                }
                Store.CustomModExecutable = exe;
                Require(Store.SetModEnabled(installed, false, registry, _ => null).Ok &&
                    !File.Exists(file) && File.Exists(file + ".disabled"), "disable " + relative);
                Require(Store.SetModEnabled(registry.Load().Single(), true, registry, _ => null).Ok &&
                    File.Exists(file) && !File.Exists(file + ".disabled"), "enable " + relative);
                Require(Store.UninstallModRecord(registry.Load().Single(), registry, _ => null).Ok &&
                    !File.Exists(file) && registry.Load().Count == 0 && File.Exists(exe), "uninstall " + relative);
            }
            Require(Store.LoadDeployedBuilds().SequenceEqual(downloads), "custom install registered a downloaded build");
            string local = Path.Combine(root, "custom-import.zip");
            using (var zip = ZipFile.Open(local, ZipArchiveMode.Create))
            {
                using (var dll = zip.CreateEntry("mods/user.dll").Open()) dll.WriteByte(1);
                using (var proxy = zip.CreateEntry("proxy/winmm.dll").Open()) proxy.WriteByte(2);
            }
            Directory.CreateDirectory(Path.Combine(dir, "DLL_Loader"));
            Require(Store.LocalImportLayout(local) == "auto-larp", "local ZIP layout");
            var imported = Store.ImportLocalModToRepos(local, [Selected()], registry: registry, runningProcessChecker: _ => null);
            Require(imported.Ok, imported.Summary + string.Join(";", imported.Details.Select(d => d.Message)));
            Require(
                File.Exists(Path.Combine(dir, "DLL_Loader/dlls/user.dll")) && !File.Exists(Path.Combine(dir, "winmm.dll")) &&
                Store.UninstallModRecord(registry.Load().Single(), registry, _ => null).Ok, "local layout or import");
            var managed = LauncherInstalledBuilds.Record(new InstalledBuild
            {
                Repo = "demo/custom-managed", Version = "1", BuildId = "desktop", Directory = dir, FileName = "port.exe"
            });
            try
            {
                var targets = Store.LoadManualModTargets();
                Require(targets.Count(t => t.Directory == dir && t.Repo == managed.Repo) == 1 &&
                    !targets.Any(t => t.IsCustom), "duplicate custom target for a managed build");
            }
            finally { LauncherInstalledBuilds.Forget(managed.Repo, managed.Version, managed.BuildId); }
        }
        finally
        {
            Store.CustomModExecutable = originalExe;
            Store.AcquireRepoWriteLock = originalLock;
        }
    }
}
