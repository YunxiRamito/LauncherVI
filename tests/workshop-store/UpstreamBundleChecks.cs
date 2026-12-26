using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherVI;

internal static class UpstreamBundleChecks
{
    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        const string oldLarp = "499cdbd3e5a0d3d32eba5689a3531c4bdc996dbf641d42320f0de3c4d23463ea";
        const string newLarp = "480609eb6048bfa68319c38ed4b0310e8ff0346d68ae27d82520bc67fb3f90bc";
        const string darner = "81c969857d45c5081376b77d2fdc1965701e415bd3a9864126dd71951efe7224";
        Require(ModMenu.IsReviewedKeroseneRelease("0.14.5-alpha", oldLarp) &&
            ModMenu.IsReviewedKeroseneRelease("0.15.0-alpha", newLarp) &&
            !ModMenu.IsReviewedKeroseneRelease("0.15.0-alpha", oldLarp) &&
            !ModMenu.IsReviewedKeroseneRelease("0.15.0-alpha", darner) &&
            !ModMenu.IsReviewedKeroseneRelease("0.16.0-alpha", newLarp), "Kerosene release identity");

        foreach (var id in new[] { "vicehook", "kerosene" })
        {
            using var memory = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, true))
                zip.CreateEntry("mods/unreviewed.dll");
            Verify(root, id, "0.0.1", memory.ToArray(), false);
        }
    }

    // Optional offline check against the publisher archives. Never load any binaries.
    internal static void VerifyArchives(string root, string archives)
    {
        foreach (var (id, version, name) in new[]
        {
            ("vicehook", "0.31.0", "ViceHook-0.31.0-windows-x64.zip"),
            ("kerosene", "0.14.5-alpha", "Kerosene-0.14.5-alpha-larp.zip"),
            ("native-quit", "0.4.2", "NativeQuit-v0.4.2.zip"),
            ("native-first-person", "0.5.0", "NativeFirstPerson-v0.5.0.zip")
        })
            Verify(root, id, version, File.ReadAllBytes(Path.Combine(archives, name)), true);
    }

    internal static void VerifyKerosene(string root, string previous, string latest)
    {
        var original = File.ReadAllBytes(previous);
        var next = File.ReadAllBytes(latest);
        Verify(Path.Combine(root, "mismatch"), "kerosene", "0.15.0-alpha", original, false);
        Verify(Path.Combine(root, "fresh"), "kerosene", "0.15.0-alpha", next, true);
        Verify(Path.Combine(root, "upgrade"), "kerosene", "0.14.5-alpha", original, true, next);
    }

    private static void Verify(string root, string id, string version, byte[] bytes, bool reviewed,
        byte[]? keroseneUpgrade = null)
    {
        bool vice = id == "vicehook";
        string folder = Directory.CreateDirectory(Path.Combine(root, "bundle-" + id)).FullName;
        string layout = vice ? "mods-dir" : "vise-plugins";
        var metadata = new Dictionary<string, object>
        {
            ["id"] = "community." + id, ["kind"] = "mod", ["packageMode"] = "mod-package",
            ["version"] = version, ["minLauncherVersion"] = "1.0.5", ["installLayout"] = layout,
            [vice ? "package" : "visePackage"] = new
            {
                url = $"https://github.com/fixture/{id}/releases/download/v{version}/archive.zip",
                hosting = "github", sizeBytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
            }
        };
        var item = LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new { items = new[] { metadata } }))
            .Items.Single() with { MinLauncherVersion = "" };
        var registry = new LauncherWorkshopRegistry(Path.Combine(root, id + "-inventory.json"));
        var target = new ModTargetBuild("gamingwithhomie/larp", "1", "default", folder, "game.exe");
        using var http = new HttpClient(new RoutingWorkshopHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
        ModBatchOperationResult Install(WorkshopModUpdate? update = null) => LauncherWorkshopStore.SyncModAcrossReposAsync(
            item, [target], [], null, default, registry, http, _ => null, update: update).GetAwaiter().GetResult();

        if (!vice)
        {
            File.WriteAllText(Path.Combine(folder, "vise_core.dll"), "loader");
            if (id == "kerosene")
            {
                Require(!Install().Ok && registry.Load().Count == 0, "missing VISE bridge accepted");
                File.WriteAllText(Path.Combine(folder, "ViceHook.dll"), "bridge");
            }
        }
        string destination = Directory.CreateDirectory(Path.Combine(folder, vice ? "mods" : "plugins")).FullName;
        if (!reviewed)
        {
            Require(!Install().Ok && registry.Load().Count == 0 && !Directory.EnumerateFileSystemEntries(destination).Any(),
                id + " unreviewed archive installed");
            return;
        }

        string neighbor = Path.Combine(destination, "ViceMenu.ini");
        File.WriteAllText(neighbor, "keep");
        if (vice)
        {
            foreach (var ext in new[] { ".off", ".disabled", "" })
            {
                string foreign = Path.Combine(destination, "ViceHook.dll" + ext);
                File.WriteAllText(foreign, "external");
                Require(!Install().Ok && File.ReadAllText(foreign) == "external" && registry.Load().Count == 0,
                    "overwrote an existing or disabled file");
                File.Delete(foreign);
            }
        }
        var installed = Install();
        Require(installed.Ok, id + " " + installed.Summary);
        var record = registry.Load().Single();
        if (vice)
            Require(record.Files.ToHashSet().SetEquals(["mods/ViceHook.dll", "mods/ViceMenu.asi",
                "mods/ViceLua.asi", "mods/ViceLuau.asi"]), "unexpected ViceHook file list");
        else if (id == "kerosene")
        {
            CheckKerosene(record, version == "0.14.5-alpha" ? 239 : 50);
            if (keroseneUpgrade != null)
            {
                string config = Path.Combine(destination, "Kerosene/settings.ini");
                string glyph = Path.Combine(destination, "Kerosene/pricedown/g_033.png");
                File.WriteAllText(config, "language=en-US\ncustom_key=keep\n");
                File.WriteAllText(glyph, "custom");
                bytes = keroseneUpgrade;
                item = item with { Version = "0.15.0-alpha", SizeBytes = bytes.Length,
                    PackageSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() };
                var update = LauncherWorkshopStore.FindModUpdates([item], [record], [target]).Single();
                var result = Install(update);
                Require(result.Ok, result.Summary);
                record = registry.Load().Single();
                CheckKerosene(record, 50);
                Require(record.Version == item.Version && File.ReadAllText(glyph) == "custom" &&
                    Directory.GetFiles(Path.GetDirectoryName(glyph)!).Length == 1, "old glyph ownership");
                var menu = ModMenu.Resolve([record])!;
                var values = menu.Read();
                Require(values["language"].GetString() == "en-US", "existing settings not loaded");
                foreach (var field in menu.Inputs) values.TryAdd(field.Key, field.Default);
                values["language"] = JsonSerializer.SerializeToElement("zh-CN");
                menu.Save(values);
                Require(LauncherWorkshopStore.UninstallModRecord(record, registry, _ => null).Ok &&
                    File.ReadAllText(config).Contains("language=zh-CN") && File.ReadAllText(config).Contains("custom_key=keep") &&
                    File.ReadAllText(glyph) == "custom" && File.ReadAllText(neighbor) == "keep" &&
                    Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Length == 3,
                    "Kerosene upgrade or uninstall changed personal files");
                return;
            }
        }
        else
            Require(record.Files.Count == 2 && ModMenu.Resolve([record]) is { HasBindings: true, MissingConfig: false },
                id + " official config profile missing");
        Require(LauncherWorkshopStore.UninstallModRecord(record, registry, _ => null).Ok &&
            File.ReadAllText(neighbor) == "keep" && Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Length == 1,
            id + " uninstall changed unrelated files or left package files behind");
        Console.WriteLine($"PASS  {id} {version} ({record.Files.Count} files)");
    }

    private static void CheckKerosene(WorkshopInstalledRecord record, int count)
    {
        Require(record.Files.Count == count && record.Files.Contains("plugins/Kerosene.asi") &&
            record.Files.All(f => f == "plugins/Kerosene.asi" || f.StartsWith("plugins/Kerosene/") &&
                Path.GetExtension(f) is ".png" or ".txt" or ".ini" or ".json"), "unexpected Kerosene files");
        Require(ModMenu.Resolve([record]) is { HasBindings: true } menu && menu.Inputs.Count() == 19,
            "Kerosene menu missing");
    }
}
