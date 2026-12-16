using System.IO.Compression;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherVI.PluginManifestChecks;

internal static class DanmakuMigrationChecks
{
    // Supply an archived launcher ZIP and a disposable test directory, never an installed launcher.
    internal static void Run(string archive, string temporaryRoot, Action<string, bool> check)
    {
        const string id = "com.launcher.danmaku";
        const string dll = "LauncherV.Danmaku.dll";
        string root = Directory.CreateDirectory(Path.Combine(temporaryRoot, $"danmaku-{Guid.NewGuid():N}")).FullName;
        string install = Path.Combine(root, "install");
        string data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        string old = Path.Combine(install, "plugins", id);
        string user = Path.Combine(data, "plugins", id);
        string widget = DanmakuWidgetPackage.Folder(install);
        using var zip = ZipFile.OpenRead(archive);
        void Put(string folder, string name)
        {
            string path = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var entry = zip.GetEntry($"plugins/{id}/{name}") ?? throw new IOException($"Missing {name}");
            entry.ExtractToFile(path, true);
        }
        void Populate(string folder)
        {
            foreach (string name in new[] { "plugin.json", dll, "LauncherV.Danmaku.deps.json",
                "assets/whale/whale_001.png", "assets/whale/README.md" }) Put(folder, name);
        }

        void Cleanup() => DanmakuWidgetPackage.Cleanup(install, data, Console.WriteLine);
        Populate(old);
        Populate(user);
        Cleanup();
        check("absent replacement preserves old plugins", File.Exists(Path.Combine(old, dll)) && File.Exists(Path.Combine(user, dll)));
        Populate(widget);
        File.WriteAllText(Path.Combine(widget, dll), "not an assembly");
        Cleanup();
        check("broken replacement preserves old plugin", File.Exists(Path.Combine(old, dll)));
        Put(widget, dll);
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(Path.Combine(widget, "plugin.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        check("only exact built-in widget may load", DanmakuWidgetPackage.MayLoad(manifest, widget, install, true) &&
            !DanmakuWidgetPackage.MayLoad(manifest, old, install, true) &&
            !DanmakuWidgetPackage.MayLoad(manifest, user, install, false) &&
            !DanmakuWidgetPackage.MayLoad(manifest, widget, install, false));
        check("reserved ID is case insensitive and other plugins are unaffected",
            DanmakuWidgetPackage.ReservedId(id.ToUpperInvariant()) &&
            DanmakuWidgetPackage.MayLoad(new PluginManifest { Id = "example" }, user, install, false));

        string custom = Path.Combine(old, "assets", "whale", "README.md");
        File.WriteAllText(custom, "my notes");
        File.WriteAllText(Path.Combine(old, "other.txt"), "user data");
        File.WriteAllText(Path.Combine(old, "settings.json"), """{"opacity":"0.2"}""");
        File.WriteAllText(Path.Combine(user, "settings.json"), """{"opacity":"0.5"}""");
        string primary = Path.Combine(data, "plugin-settings", id + ".json");
        File.AppendAllText(Path.Combine(old, dll), "modified");
        File.AppendAllText(Path.Combine(user, "plugin.json"), " ");
        Cleanup();
        check("customized DLL or manifest preserves the entire copy", File.Exists(Path.Combine(old, dll)) &&
            File.Exists(Path.Combine(user, dll)) && !File.Exists(primary));

        Put(old, dll);
        Put(user, "plugin.json");
        string linked = Path.Combine(root, "linked");
        Directory.Move(user, linked);
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("pwsh")
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "-NoProfile", "-Command",
                    "New-Item -ItemType Junction -Path $env:TEST_LINK -Target $env:TEST_SOURCE -ErrorAction Stop | Out-Null" },
                Environment = { ["TEST_LINK"] = user, ["TEST_SOURCE"] = linked },
            };
            using var process = System.Diagnostics.Process.Start(start)!;
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Cannot create test junction.");
            File.AppendAllText(Path.Combine(old, "plugin.json"), " ");
            Cleanup();
            check("junction to a known official copy is untouched", File.Exists(Path.Combine(linked, dll)) && !File.Exists(primary));
        }
        finally { if (Directory.Exists(user)) Directory.Delete(user); }
        Directory.Move(linked, user);
        Put(old, "plugin.json");
        Cleanup();
        check("old official files removed from both roots", !File.Exists(Path.Combine(old, dll)) &&
            !File.Exists(Path.Combine(user, dll)) && !File.Exists(Path.Combine(old, "plugin.json")) &&
            !File.Exists(Path.Combine(old, "assets", "whale", "whale_001.png")));
        check("only known files removed, user and legacy settings preserved",
            File.ReadAllText(custom) == "my notes" && File.Exists(Path.Combine(old, "other.txt")) &&
            File.Exists(Path.Combine(old, "settings.json")) && File.Exists(Path.Combine(user, "settings.json")) &&
            File.ReadAllText(primary) == """{"opacity":"0.5"}""");
        Populate(user);
        File.WriteAllText(primary, """{"opacity":"0.7"}""");
        Cleanup();
        Cleanup();
        check("current widget and current preferences survive repeated cleanup", File.Exists(Path.Combine(widget, dll)) &&
            File.Exists(Path.Combine(widget, "assets", "whale", "whale_001.png")) &&
            File.ReadAllText(primary) == """{"opacity":"0.7"}""");
    }
}
