using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static class UpstreamNativeChecks
{
    internal static void Run(string root)
    {
        Check(root, "community.native-quit", "NativeQuit", "0.4.1", "0.4.2",
            "93f824bfd40ac62a85f7f5f90f7a7b3add2c4756d98fdb4c8cb1026369e07ab6",
            "save_before_quit = true\nlanguage = auto\nskip_confirmation = false\n", "save_before_quit");
        Check(root, "community.native-first-person", "NativeFirstPerson", "0.4.0", "0.5.0",
            "bced8855b6c4fe39db2dd95ae0e47791f1d70d5eec5fd63463fea4f626385b5a",
            "fov_on_foot = 90\nfov_in_vehicle = 90\npause_menu = true\n", "fov_on_foot");
    }

    private static byte[] Zip(params (string Name, string Text)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        return buffer.ToArray();
    }

    private static void Check(string root, string id, string name, string previousVersion, string version,
        string releaseDigest, string settings, string field)
    {
        void Require(bool valid, string detail)
        {
            if (!valid) throw new InvalidOperationException($"{name}: {detail}");
        }

        string folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var registry = new LauncherWorkshopRegistry(Path.Combine(folder, "registry.json"));
        ModTargetBuild Target(string key, string prefix)
        {
            string build = Path.Combine(folder, key);
            string loader = Directory.CreateDirectory(Path.Combine(build, prefix)).FullName;
            File.WriteAllText(Path.Combine(loader, "vise_core.dll"), "loader");
            return new ModTargetBuild("fixture/" + name + "-" + key, "1", key, build, "game.exe");
        }
        var old = Target("upgrade", "");
        var fresh = Target("fresh", "bin/vise");
        string asi = name + ".asi", ini = name + ".ini", menu = id + ".vi-menu.json";
        string defaults = settings + "warn_outdated_vise = true\ncheck_updates = true\n";
        string custom = defaults.Replace("check_updates = true", "check_updates = false") + "; keep this comment\n";
        string url = $"https://github.com/0xAuro/{name}/releases/download/v{version}/{name}-v{version}.zip";
        byte[] payload = [];
        int downloads = 0;
        using var http = new HttpClient(new RoutingWorkshopHandler(request =>
        {
            if (request.RequestUri?.AbsoluteUri == url) downloads++;
            else Require(request.RequestUri?.Host == "dl.ramirinko.top", "unexpected download source");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }));
        WorkshopItem Item(byte[] bytes, bool legacy = false)
        {
            payload = bytes;
            var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
            {
                items = new[] { new
                {
                    id, kind = "mod", packageMode = "mod-package", installLayout = "vise-plugins",
                    version = legacy ? previousVersion : version, minLauncherVersion = "1.0.5",
                    visePackage = new
                    {
                        url = legacy ? $"workshop/mods/{id}/old.zip" : url, hosting = legacy ? "" : "github",
                        sizeBytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
                    }
                } }
            })).Items.Single();
            Require(item.TryPackage(out _) && item.EffectiveDependencies.Contains("community.vise"), "invalid test metadata");
            return item with { MinLauncherVersion = "" }; // Test assembly version is independent of the application.
        }
        ModBatchOperationResult Install(WorkshopItem item, ModTargetBuild target, WorkshopModUpdate? update = null) =>
            LauncherWorkshopStore.SyncModAcrossReposAsync(item, [target], [], null, default, registry, http,
                _ => null, update: update).GetAwaiter().GetResult();

        string newBinary = "new-" + name;
        var entry = (asi, newBinary);
        var config = (ini, defaults);
        foreach (var invalid in new[]
        {
            Zip(entry), Zip(entry, config, ("extra.dll", "foreign")), Zip(entry, config, (asi.ToUpperInvariant(), "duplicate")),
            Zip(entry, config, ("other/file.txt", "nested")), Zip(entry, ("../" + ini, defaults))
        })
        {
            var result = Install(Item(invalid), fresh);
            Require(!result.Ok && registry.Load().Count == 0 &&
                Directory.GetFiles(fresh.Directory, "*", SearchOption.AllDirectories).Length == 1,
                "malformed root archive accepted or left files behind");
        }

        string legacyMenu = JsonSerializer.Serialize(new
        {
            schema = 1, fields = new[] { new
            {
                key = "check_updates", type = "toggle", label = new { en = "Updates" }, @default = true,
                binding = new { file = "plugins/" + ini, format = "ini", key = "check_updates", trueValue = "true", falseValue = "false" }
            } }
        });
        var legacy = Install(Item(Zip(("plugins/" + asi, "old"), ("plugins/" + ini, defaults),
            ("plugins/" + menu, legacyMenu)), legacy: true), old);
        Require(legacy.Ok, "legacy installation failed " + legacy.Summary);
        File.WriteAllText(Path.Combine(old.Directory, "plugins", ini), custom);
        var current = Item(Zip(entry, config));
        downloads = 0;
        var update = LauncherWorkshopStore.FindModUpdates([current], registry.Load(), [old]).Single();
        var upgraded = Install(current, old, update);
        Require(upgraded.Ok && downloads == 1, "GitHub upgrade failed " + upgraded.Summary);
        var installed = Install(current, fresh);
        Require(installed.Ok, "fresh install failed " + installed.Summary);

        foreach (var target in new[] { old, fresh })
        {
            string plugins = Path.Combine(target.Directory, target == old ? "plugins" : "bin/vise/plugins");
            string binary = Path.Combine(plugins, asi), path = Path.Combine(plugins, ini), declaration = Path.Combine(plugins, menu);
            string expected = target == old ? custom : defaults;
            WorkshopInstalledRecord Record() => registry.FindForTarget("mod", id, target.Repo, target.Directory)!;
            var record = Record();
            Require(record.Files.Count == 2 && !File.Exists(declaration) && record.Sha256 == current.PackageSha256 &&
                record.Version == version && File.ReadAllText(binary) == newBinary && File.ReadAllText(path) == expected,
                "payload or ledger mismatch");
            // The synthetic ZIP must not activate a profile. Check the reviewed digest on a detached record only.
            Require(ModMenu.Resolve([record]) == null, "unreviewed archive enabled built-in menu");
            var reviewed = Record();
            reviewed.Sha256 = releaseDigest;
            var resolved = ModMenu.Resolve([reviewed]);
            Require(resolved != null && resolved.Inputs.Any(f => f.Key == field && f.Label.Count == 4) &&
                resolved.Read()["check_updates"].GetBoolean() == (target == fresh) && !resolved.MissingConfig,
                "localized menu or INI binding missing");
            File.Delete(binary);
            File.WriteAllText(Path.Combine(target.Directory, target.FileName), "test");
            LauncherInstalledBuilds.Record(new InstalledBuild
            {
                Repo = target.Repo, Version = target.Version, BuildId = target.BuildId, FileName = target.FileName,
                Directory = target.Directory, SizeBytes = 4
            });
            try
            {
                var repair = LauncherWorkshopStore.RepairModRecordAsync(record, [current], null, default, registry, http,
                    _ => null).GetAwaiter().GetResult();
                Require(repair.Ok && File.ReadAllText(binary) == newBinary && File.ReadAllText(path) == expected &&
                    Record().Sha256 == current.PackageSha256, "repair failed " + repair.Message);
            }
            finally { LauncherInstalledBuilds.ForgetRepository(target.Repo); }
            string neighbor = Path.Combine(plugins, "neighbor.asi");
            File.WriteAllText(neighbor, "other");
            var removed = LauncherWorkshopStore.UninstallModRecord(Record(), registry, _ => null);
            Require(removed.Ok && !File.Exists(binary) && !File.Exists(declaration) && File.ReadAllText(neighbor) == "other" &&
                (target == old ? File.ReadAllText(path) == custom : !File.Exists(path)), "uninstall ownership mismatch");
        }
        Require(registry.Load().Count == 0, "stale records after uninstall");
    }
}
