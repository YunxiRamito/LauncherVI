using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherVI;

internal static class CompatibilityModChecks
{
    internal static void Run(string testRoot, Action<string> installSignedTestEntries) =>
        LauncherWorkshopStore.CheckCompatibilityMods(testRoot, installSignedTestEntries);
}

internal static partial class LauncherWorkshopStore
{
    internal static void CheckCompatibilityMods(string testRoot, Action<string> installSignedTestEntries)
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        static byte[] Archive(params (string Name, string Value)[] files)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
                foreach (var file in files)
                {
                    using var entry = zip.CreateEntry(file.Name).Open();
                    entry.Write(Encoding.UTF8.GetBytes(file.Value));
                }
            return stream.ToArray();
        }

        static string Catalog(string id, string version, string fileName, byte[] data) =>
            JsonSerializer.Serialize(new { items = new[]
            {
                new
                {
                    id, version, kind = "mod", packageMode = "mod-package", installLayout = "vise-plugins",
                    dependencies = new[] { "community.vise" },
                    visePackage = new { url = $"https://dl.ramirinko.top/workshop/mods/{id}/{version}/{fileName}",
                        sizeBytes = data.Length, sha256 = Hash(data) }
                }
            } });

        const string embedded = "480609eb6048bfa68319c38ed4b0310e8ff0346d68ae27d82520bc67fb3f90bc";
        const string darner = "81c969857d45c5081376b77d2fdc1965701e415bd3a9864126dd71951efe7224";
        const string subId = "community.leonidasub";
        byte[] bundle = Archive(("mods/Kerosene.asi", "fixture"), ("mods/Kerosene/locales/en-US.ini", "ok"));
        var kero = LauncherWorkshopCatalogParser.ParseExtensionsJson(
            Catalog(KeroseneId, "0.16.0-alpha", "Kerosene-0.16.0-alpha-larp.zip", bundle)).Items.Single();
        byte[] sub = Archive(("WORKSHOP.txt", LeonidaManifest), ("CHANGELOG.md", "-"), ("LICENSE", "-"),
            ("NOTICE.md", "-"), ("README.en.md", "-"), ("README.md", "-"), ("THIRD-PARTY-LICENSES.txt", "-"),
            ("plugins/LeonidaSub.asi", "fixture"), ("plugins/LeonidaSub.example.toml", "[general]"));
        string subCatalog = Catalog(subId, "1.0.1", "LeonidaSub-1.0.1-vise.zip", sub);
        var leonida = LauncherWorkshopCatalogParser.ParseExtensionsJson(subCatalog).Items.Single();

        installSignedTestEntries("[]");
        foreach (var item in new[] { kero, leonida })
        {
            Require(NeedsCompatibility(item) && !IsCompatibleWorkshopPackage(item), "unsigned release");
            foreach (var invalid in new[]
            {
                item with { MinLauncherVersion = "999.0" }, item with { InstallLayout = "mods-dir" },
                item with { Capabilities = ["custom"] }, item with { Dependencies = ["custom"] },
                item with { PackageUrl = item.PackageUrl + "?override" }, item with { ConfigPath = "other.ini" },
                item with { PackageSha256 = embedded }, item with { SizeBytes = 0 }
            })
                Require(!NeedsCompatibility(invalid), "invalid entry requires a fetch");
        }
        var signedSub = new
        {
            id = subId, version = leonida.Version, packageSha256 = Hash(sub),
            asiBytes = 7, asiSha256 = Hash("fixture"u8.ToArray()), exampleSha256 = Hash("[general]"u8.ToArray()),
            subtitleManifestSha256 = WorkshopCompatibilityManifest.SubtitleDigest
        };
        var signedKero = new { id = KeroseneId, version = kero.Version, packageSha256 = Hash(bundle) };
        void Sign(params object[] rows) => installSignedTestEntries(JsonSerializer.Serialize(rows));
        Sign(signedKero, signedSub);
        foreach (var item in new[] { kero, leonida })
            Require(IsCompatibleWorkshopPackage(item) &&
                !IsCompatibleWorkshopPackage(item with { PackageSha256 = new string('0', 64) }) &&
                !IsCompatibleWorkshopPackage(item with { InstallLayout = "mods-dir" }) &&
                !IsCompatibleWorkshopPackage(item with { Dependencies = ["other"] }) &&
                !IsCompatibleWorkshopPackage(item with { PackageUrl = item.PackageUrl + "?test" }),
                "signed release scope");

        string root = Directory.CreateDirectory(Path.Combine(testRoot, "compat")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var prior = new WorkshopInstalledRecord
        {
            Id = KeroseneId, Kind = "mod", Version = "0.15.0-alpha", InstalledPath = folder, Sha256 = embedded,
            InstallLayout = "mods-dir"
        };
        Require(!InspectModInstalls(kero, [prior]).HasUpdate,
            "unapproved layout change advertised");
        prior.InstallLayout = kero.InstallLayout;
        Require(InspectModInstalls(kero, [prior]).HasUpdate, "signed update hidden");
        Require(!InspectModInstalls(kero with { MinLauncherVersion = "999.0" }, [prior]).HasUpdate,
            "blocked update advertised");
        File.WriteAllText(Path.Combine(folder, "vise_core.dll"), "loader");
        File.WriteAllText(Path.Combine(folder, "ViceHook.dll"), "bridge");
        var registry = new LauncherWorkshopRegistry(Path.Combine(root, "inventory.json"));
        var target = new ModTargetBuild("gamingwithhomie/larp", "1", "default", folder, "game.exe");
        using var http = new HttpClient(new RoutingWorkshopHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bundle) }));
        var result = SyncModAcrossReposAsync(kero, [target], [], null, default, registry, http, _ => null)
            .GetAwaiter().GetResult();
        Require(result.Ok, result.Summary);
        var installed = registry.Load().Single();
        Require(ModMenu.Resolve([installed]) is { HasBindings: true } menu && menu.Inputs.Count() == 19,
            "signed Kerosene menu");
        string package = Path.Combine(root, "sub.zip");
        string catalog = Path.Combine(root, "catalog.json");
        File.WriteAllBytes(package, sub);
        File.WriteAllText(catalog, subCatalog);
        CheckLeonidaRelease(catalog, package);
        Sign(signedSub with { asiSha256 = new string('1', 64) });
        try
        {
            CheckLeonidaRelease(catalog, package);
            throw new InvalidOperationException("wrong inner digest accepted");
        }
        catch (InvalidDataException) { }
        Sign(signedKero with { version = "0.15.0-alpha" }, signedSub with { version = "0.2.9" });
        Require(!ModMenu.IsReviewedKeroseneRelease("0.15.0-alpha", Hash(bundle)) &&
            !IsLeonidaPackage(leonida with { Version = "0.2.9",
                PackageUrl = leonida.PackageUrl!.Replace("1.0.1", "0.2.9") }), "embedded versions overridden");
        Sign(signedKero with { packageSha256 = embedded }, signedSub with { packageSha256 = Leonida029Sha256 });
        Require(!ModMenu.IsReviewedKeroseneRelease(kero.Version, embedded) &&
            !IsLeonidaPackage(leonida with { PackageSha256 = Leonida029Sha256 }) &&
            !IsLeonidaPackage(leonida with { Version = "1.0.0", PackageSha256 = Leonida029Sha256,
                PackageUrl = leonida.PackageUrl!.Replace("1.0.1", "1.0.0") }), "embedded digest relabelled");
        Sign(signedKero with { packageSha256 = darner });
        Require(!ModMenu.IsReviewedKeroseneRelease(kero.Version, darner), "Darner relabelled as LARP");
        Sign();
        Require(!InspectModInstalls(kero, [prior]).HasUpdate, "withdrawn release advertised");
        Require(!IsCompatibleWorkshopPackage(kero) && !IsCompatibleWorkshopPackage(leonida) &&
            ModMenu.IsReviewedKeroseneRelease("0.15.0-alpha", embedded), "withdrawal and embedded fallback");
        Require(UninstallModRecord(installed, registry, _ => null).Ok, "withdrawal blocked uninstall");
    }
}
