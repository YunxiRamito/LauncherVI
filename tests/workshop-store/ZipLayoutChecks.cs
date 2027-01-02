using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI;
using LauncherVI.Mcp;

internal static class ZipLayoutChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static byte[] Zip(string[] names, int? lastAttributes = null)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            foreach (string name in names)
            {
                var entry = zip.CreateEntry(name);
                if (name == names[^1] && lastAttributes.HasValue) entry.ExternalAttributes = lastAttributes.Value;
                if (name.EndsWith('/')) continue;
                using var output = entry.Open();
                output.Write("sample"u8);
            }
        }
        return stream.ToArray();
    }

    internal static void Run(string testRoot, Action<string, Action> check)
    {
        string root = Directory.CreateDirectory(Path.Combine(testRoot, "native-zip")).FullName;
        ModTargetBuild Target(string name) => new("test/zip", "v1", name,
            Directory.CreateDirectory(Path.Combine(root, name)).FullName);
        string input = Path.Combine(root, "local.zip");
        var reg = new LauncherWorkshopRegistry(Path.Combine(root, "ledger.json"));
        byte[] data = [];
        using var http = new HttpClient(new MockZipHandler(() => data));
        WorkshopItem Item(string layout = "mods-dir") => LauncherWorkshopCatalogParser.ParseExtensionsJson(JsonSerializer.Serialize(new
        {
            items = new[] { new { id = "community.zip", kind = "mod", packageMode = "mod-package", version = "1.0",
                installLayout = layout, package = new { url = "workshop/zip.zip",
                    sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), sizeBytes = data.Length } } }
        })).Items.Single();
        LauncherWorkshopStore.ModFilePreview Preview(ModTargetBuild target, WorkshopItem item) =>
            LauncherWorkshopStore.PreviewModFilesAsync(item, [target], "en", default, http).GetAwaiter().GetResult().Single();
        ModBatchOperationResult Install(ModTargetBuild target, WorkshopItem item) =>
            LauncherWorkshopStore.SyncModAcrossReposAsync(item, [target], [], null, default, reg, http, _ => null)
                .GetAwaiter().GetResult();
        ModBatchOperationResult Import(ModTargetBuild target)
        {
            File.WriteAllBytes(input, data);
            return LauncherWorkshopStore.ImportLocalModToRepos(input, [target], registry: reg, runningProcessChecker: _ => null);
        }

        foreach (string prefix in new[] { "Foo-v1/mods/", "DLL_Loader/dlls/", "Foo-v1/DLL_Loader/dlls/" })
        {
            check($"Native ZIP {prefix} maps identically in preview, Workshop deployment and local import", () =>
            {
                string key = prefix.Replace('/', '_');
                string readme = prefix.StartsWith("Foo-v1/") ? "Foo-v1/README.md" : "README.txt";
                data = Zip([prefix, readme, prefix + "Foo.dll", prefix + "Foo/data.ini", prefix + "Foo/assets/extra.txt"]);
                var item = Item("auto-larp");
                foreach (bool loader in new[] { false, true })
                {
                    var target = Target(key + loader);
                    if (loader) Directory.CreateDirectory(Path.Combine(target.Directory, "DLL_Loader"));
                    string dest = loader ? "DLL_Loader/dlls/" : "mods/";
                    string[] expected = [dest + "Foo.dll", dest + "Foo/data.ini", dest + "Foo/assets/extra.txt"];
                    var plan = Preview(target, item);
                    Require(plan.Added.SequenceEqual(expected) && plan.Existing.Length == 0,
                        "preview mapped " + string.Join(", ", plan.Added));
                    Require(!Directory.EnumerateFiles(target.Directory, "*", SearchOption.AllDirectories).Any(), "preview wrote files");
                    var result = Install(target, item);
                    Require(result.Ok, result.Summary);
                    var record = reg.Load().Single(r => r.InstalledPath == target.Directory);
                    Require(record.Files.SequenceEqual(expected) && expected.All(f =>
                        File.ReadAllText(Path.Combine(target.Directory, f)) == "sample"), "unexpected deployment or ledger");
                }
                var local = Target(key + "-local");
                var imported = Import(local);
                Require(imported.Ok && reg.Load().Single(r => r.InstalledPath == local.Directory).Files is
                    ["mods/Foo.dll", "mods/Foo/data.ini", "mods/Foo/assets/extra.txt"], "local import: " + imported.Summary);
            });
        }

        check("Native ZIP imported locally tracks normalized files through disable and uninstall", () =>
        {
            var target = Target("local-toggle");
            data = Zip(["Foo-v1/README.md", "Foo-v1/mods/Foo.dll", "Foo-v1/mods/Foo/data.ini"]);
            var result = Import(target);
            Require(result.Ok, result.Summary);
            WorkshopInstalledRecord Current() => reg.Load().Single(r => r.InstalledPath == target.Directory);
            Require(Current().Files is ["mods/Foo.dll", "mods/Foo/data.ini"], "imported " + string.Join(", ", Current().Files));
            Require(LauncherWorkshopStore.SetModEnabled(Current(), false, reg, _ => null).Ok &&
                File.Exists(Path.Combine(target.Directory, "mods/Foo.dll.disabled")), "toggle missed the normalized DLL");
            Require(LauncherWorkshopStore.UninstallModRecord(Current(), reg, _ => null).Ok &&
                !Directory.EnumerateFiles(target.Directory, "*", SearchOption.AllDirectories).Any(), "left files behind");
        });

        check("Native ZIP honors occupied normalized paths, including disabled files", () =>
        {
            var target = Target("occupied");
            string existing = Path.Combine(Directory.CreateDirectory(Path.Combine(target.Directory, "mods")).FullName, "Foo.asi.disabled");
            File.WriteAllText(existing, "personal");
            data = Zip(["README", @"Foo-v1\MODS\Foo.asi", "Foo-v1/MODS/Foo/data.ini"]);
            var item = Item();
            var preview = Preview(target, item);
            Require(preview.Existing is ["mods/Foo.asi"] && preview.Added is ["mods/Foo/data.ini"], "missed collision");
            Require(!Install(target, item).Ok && !Import(target).Ok && File.ReadAllText(existing) == "personal" &&
                Directory.EnumerateFiles(target.Directory, "*", SearchOption.AllDirectories).Count() == 1 &&
                reg.Load().All(r => r.InstalledPath != target.Directory), "conflict changed a file or ledger");
        });

        check("Native ZIP preserves ordinary layouts, non-native modes and migration previews", () =>
        {
            var target = Target("unchanged");
            data = Zip(["Foo/Foo.dll", "Foo/README.md"]);
            Require(Preview(target, Item()).Added is ["mods/Foo/Foo.dll", "mods/Foo/README.md"], "guessed a flat wrapper");
            data = Zip(["mods/Foo.dll", "mods/Foo/mods/text.ini", "proxy/other.dll"]);
            Require(Preview(target, Item()).Added is ["mods/Foo.dll", "mods/Foo/mods/text.ini"], "changed an existing layout");
            data = Zip(["Foo/mods/sub/dependency.dll", "Foo/mods/data.ini"]);
            Require(Preview(target, Item()).Added is ["mods/Foo/mods/sub/dependency.dll", "mods/Foo/mods/data.ini"],
                "treated a nested DLL as an entry point");
            data = Zip(["Foo/mods/Demo.dll"]);
            Require(Preview(target, Item("appdata-mods")).Added is ["Foo/mods/Demo.dll"] &&
                Preview(target, Item("proxy-root")).Added is ["Foo/mods/Demo.dll"], "changed non-native layout");
            File.WriteAllBytes(input, data);
            var scan = LocalModMigration.Scan(McpLocalPath.Parse(input), target, new McpFilePolicy([]), reg, default);
            Require(scan.Items.Single().Destinations is ["mods/Foo/mods/Demo.dll"], "changed migration preview");
        });

        void Reject(string name, string[] paths, int? attributes = null) => check("Native ZIP rejects " + name, () =>
        {
            var target = Target("reject-" + name);
            data = Zip(paths, attributes);
            var item = Item();
            try { Preview(target, item); throw new InvalidOperationException("preview accepted invalid archive"); }
            catch (InvalidDataException) { }
            Require(!Install(target, item).Ok && !Import(target).Ok && !Directory.EnumerateFileSystemEntries(target.Directory).Any() &&
                reg.Load().All(r => r.InstalledPath != target.Directory), "published invalid package");
        });
        const string entry = "Foo/mods/Foo.dll";
        Reject("multiple wrappers", [entry, "Bar/mods/Bar.dll"]);
        Reject("mixed layout roots", ["mods/one.dll", "DLL_Loader/dlls/other.dll"]);
        Reject("mixed flat files", [entry, "Foo/other.dll"]);
        Reject("mixed proxy", [entry, "Foo/proxy/winmm.dll"]);
        Reject("case-insensitive duplicates", [entry, @"Foo\mods\FOO.DLL"]);
        Reject("file as parent", [entry, "Foo/mods/Foo.dll/data.ini"]);
        Reject("parent traversal", [entry, "Foo/mods/../other.dll"]);
        Reject("absolute path", ["/Foo/mods/Foo.dll"]);
        Reject("link", [entry, "Foo/mods/data.ini"], unchecked((int)0xa0000000));
        Reject("directory link", [entry, "Foo/mods/"], (int)FileAttributes.ReparsePoint);
    }
}
