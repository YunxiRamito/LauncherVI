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

    private static void Verify(string root, string id, string version, byte[] bytes, bool reviewed)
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
        ModBatchOperationResult Install() => LauncherWorkshopStore.SyncModAcrossReposAsync(
            item, [target], [], null, default, registry, http, _ => null).GetAwaiter().GetResult();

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
            Require(record.Files.Count == 239 && record.Files.Contains("plugins/Kerosene.asi") &&
                record.Files.All(f => f == "plugins/Kerosene.asi" || f.StartsWith("plugins/Kerosene/") &&
                    Path.GetExtension(f) is ".png" or ".txt" or ".ini" or ".json"), "unexpected Kerosene files");
        else
            Require(record.Files.Count == 2 && ModMenu.Resolve([record]) is { HasBindings: true, MissingConfig: false },
                id + " official config profile missing");
        Require(LauncherWorkshopStore.UninstallModRecord(record, registry, _ => null).Ok &&
            File.ReadAllText(neighbor) == "keep" && Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Length == 1,
            id + " uninstall changed unrelated files or left package files behind");
        Console.WriteLine($"PASS  {id} {version} ({record.Files.Count} files)");
    }
}
