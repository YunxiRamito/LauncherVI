using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Mcp;
using Paths = LauncherVI.Engine.LauncherPaths;

// Redirect the known-folder lookup at compile time. Windows may ignore LOCALAPPDATA.
// Keep the production resolution, probe, atomic writes and restore code intact.
namespace LauncherVI.Engine
{
    internal static class Environment
    {
        internal enum SpecialFolder { LocalApplicationData, UserProfile }
        internal static string GetFolderPath(SpecialFolder folder) => folder == SpecialFolder.LocalApplicationData
            ? MigrationRestart.LocalAppData : throw new InvalidOperationException("Unexpected profile fallback");
        internal static string? GetEnvironmentVariable(string key) => key == "LAUNCHER_VI_DATA"
            ? null : throw new InvalidOperationException(key);
    }

    internal static class LauncherLog { internal static void Write(string category, string message) { } }
    internal static class LauncherIntegrity { internal static bool IsLow => false; }
}

internal static class MigrationRestart
{
    private static string Scenario => System.Environment.GetCommandLineArgs()[2];
    internal static string LocalAppData => Path.Combine(Home, Scenario);
    internal static string Home => Path.Combine(System.Environment.GetEnvironmentVariable("GTAVI_TMP")
        ?? throw new InvalidOperationException("Run with workspace.ps1"), "migration-restart");

    private static McpWindowsFiles.Chain Pin(string folder)
    {
        var path = McpLocalPath.Parse(folder);
        return new(path, path.Parts.Length);
    }

    // The hosted Windows runner puts its job workspace and user temp folder
    // on separate volumes. Never probe a contributor's other drives locally.
    private static bool Hosted => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("VI_HOSTED_CROSS_VOLUME") == "github-hosted";
    private static string RunnerTemp => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
    private const string Prefix = "GTAVI-MigrationTest-";

    internal static void RunHosted()
    {
        var job = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        Require(Hosted && !string.IsNullOrEmpty(job) && Path.IsPathFullyQualified(job) &&
            McpFilePolicy.AtOrBelow(Path.GetFullPath(Home), Path.TrimEndingDirectorySeparator(job)), "expected hosted runner temp");
        using var parent = Pin(RunnerTemp);
        var leaf = Prefix + Guid.NewGuid().ToString("N");
        var target = ValidateTarget(Path.Combine(RunnerTemp, leaf));
        ulong id;
        using (var folder = McpWindowsFiles.Create(parent.Directory, leaf, directory: true)) id = folder.Id;
        try
        {
            Run(target);
            Console.WriteLine("PASS: distinct fixed NTFS volumes verified by volume GUID");
        }
        finally
        {
            using (var owned = Pin(target)) Require(owned.Directory.Id == id, "runner fixture changed");
            Directory.Delete(target, recursive: true);
            Require(!Directory.Exists(target), "runner fixture cleanup");
            Console.WriteLine("PASS: temporary second-volume fixture removed");
        }
    }

    // The caller owns the already-created empty directory and removes it after inspection.
    private static string ValidateTarget(string target)
    {
        if (target == Home) return Home;
        var path = McpLocalPath.Parse(target);
        bool localFixture = path.Value[0] is 'D' or 'E' && path.Parts.Length == 1;
        Require((localFixture || Hosted && path.Parent.Equals(RunnerTemp, StringComparison.OrdinalIgnoreCase)) &&
            path.Leaf.StartsWith(Prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(path.Leaf[Prefix.Length..], "N", out _), "unsafe second-volume directory");
        return path.Value;
    }

    internal static void Run(string? secondVolume)
    {
        if (!Path.IsPathFullyQualified(Home) || Directory.Exists(Home)) throw new InvalidOperationException("Need fresh workspace");
        Directory.CreateDirectory(Home);
        var target = ValidateTarget(secondVolume ?? Home);
        using var root = Pin(target);
        if (secondVolume != null)
        {
            using var local = Pin(Home);
            Require(root.Directory.Volume != local.Directory.Volume, "expected another volume");
            var (names, truncated) = McpWindowsFiles.Enumerate(root.Directory, 4, default);
            Require(!truncated && names.All(n => n is "." or ".."), "second-volume directory must be empty");
        }
        File.WriteAllText(Path.Combine(Home, "target.txt"), target);
        foreach (string scenario in new[] { "default", "custom" })
        {
            var leaf = scenario + " 新目录 2";
            using (McpWindowsFiles.Create(root.Directory, leaf, directory: true)) { }
            using var pinnedCopy = Pin(Path.Combine(target, leaf));
            RunPhases(scenario);
        }
        Console.WriteLine("PASS: default and custom data roots, migration, restart, rollback and second restart");
    }

    private static void RunPhases(string scenario)
    {
        foreach (string phase in new[] { "move", "rollback", "restored" })
        {
            var start = new ProcessStartInfo(System.Environment.ProcessPath!) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(MigrationRestart).Assembly.Location);
            start.ArgumentList.Add(phase);
            start.ArgumentList.Add(scenario);
            using var child = Process.Start(start) ?? throw new InvalidOperationException(phase);
            child.WaitForExit();
            Require(child.ExitCode == 0, scenario + " " + phase);
        }
    }

    private static void Require(bool value, string check)
    {
        if (!value) throw new InvalidOperationException(check);
    }

    internal static void Phase(string[] args)
    {
        Require(args is ["move" or "rollback" or "restored", "default" or "custom"], "unexpected phase");
        bool custom = args[1] == "custom";
        var defaultRoot = Path.Combine(Home, args[1], "LauncherVI");
        var original = custom ? Path.Combine(Home, "custom-root") : defaultRoot;
        var target = ValidateTarget(File.ReadAllText(Path.Combine(Home, "target.txt")));
        var copy = Path.Combine(target, args[1] + " 新目录 2");
        using var copyPin = Pin(copy);
        var anchor = Path.Combine(defaultRoot, "data-root.txt");
        Require(Path.IsPathFullyQualified(Home) && Paths.DefaultDataDir == defaultRoot && Paths.DataRootAnchorFile == anchor,
            "unsafe default location");
        bool rollback = args[0] == "rollback";
        var source = rollback ? copy : original;
        var destination = rollback ? original : copy;
        if (custom && args[0] == "move")
        {
            Directory.CreateDirectory(defaultRoot);
            Directory.CreateDirectory(original);
            File.WriteAllText(anchor, original);
        }
        bool anchored = custom || rollback;
        Require(anchored ? File.ReadAllText(anchor) == source : !File.Exists(anchor), "persisted anchor");
        Require(Paths.DataDir == source && Paths.ConfiguredDataDir == (anchored ? source : string.Empty) &&
            Paths.Origin == (anchored ? Paths.DataDirOrigin.AnchorFile : Paths.DataDirOrigin.Default), "startup resolution");

        static string Port(string root) => Path.Combine(root, "ports", "demo", "v1");
        static string Mod(string root) => Path.Combine(Port(root), "mods", "example.dll");
        static string Registry(string root) => Path.Combine(root, "workshop-installed.json");
        static string Config(string root, string profile) => JsonSerializer.Serialize(new
        {
            profile, saves = new { dir = Path.Combine(root, "saves"), backupDir = Path.Combine(Home, "external") },
            installed = new { demo = new { portDir = Port(root), exe = "test.exe" } }
        });
        string initialSettings = Config(original, "鲸鲸");
        string copiedSettings = Config(copy, "鲸鲸");
        string originalSettings = Config(original, "原目录");
        string copySettings = Config(copy, "新目录");
        const string originalOnly = "original-only.bin";
        const string copyOnly = "copy-only.bin";
        static string Settings(string root) => Path.Combine(root, "settings.json");
        static string Save(string root) => Path.Combine(root, "saves", "one.bin");
        static string ExtraSave(string root, string name) => Path.Combine(root, "saves", name);
        static void RequireData(string settingsPath, string root, string expectedSettings, byte[] expectedSave, string check)
        {
            var config = JsonNode.Parse(File.ReadAllBytes(settingsPath))!;
            Require(settingsPath == Settings(root) && JsonNode.DeepEquals(config, JsonNode.Parse(expectedSettings)), check + " settings");
            var record = JsonNode.Parse(File.ReadAllBytes(Registry(root)))!["records"]![0]!;
            Require(record["installedPath"]!.GetValue<string>() == Port(root) &&
                record["files"]![0]!.GetValue<string>() == Mod(root) && record["fileHashes"]![Mod(root)]!.GetValue<string>() == "fixture" &&
                File.ReadAllText(Mod(root)) == "synthetic", check + " Mod destination");
            Require(File.ReadAllBytes(Path.Combine(config["saves"]!["dir"]!.GetValue<string>(), "one.bin"))
                .SequenceEqual(expectedSave), check + " configured save");
            Require(File.ReadAllBytes(Save(root)).SequenceEqual(expectedSave), check + " save");
        }

        byte[] payload = new byte[150_001];
        new Random(42).NextBytes(payload);
        byte[] originalPayload = (byte[])payload.Clone();
        originalPayload[^1] ^= 1;
        byte[] copyPayload = (byte[])payload.Clone();
        copyPayload[^1] ^= 2;
        if (args[0] == "move")
        {
            Directory.CreateDirectory(Path.Combine(original, "saves"));
            Directory.CreateDirectory(Path.GetDirectoryName(Mod(original))!);
            File.WriteAllText(Mod(original), "synthetic");
            File.WriteAllBytes(Path.Combine(Port(original), "test.exe"), [1, 2, 3]);
            File.WriteAllText(LauncherVI.Engine.LauncherInstalledBuilds.StoreFile, JsonSerializer.Serialize(new[]
            {
                new { repo = "demo", version = "1", buildId = "build", directory = Port(original), fileName = "test.exe",
                      sizeBytes = 3, extras = new { pack = new { target = Path.Combine(Port(original), "extras") } } }
            }));
            File.WriteAllText(Registry(original), JsonSerializer.Serialize(new
            {
                schemaVersion = 2, records = new[] { new { id = "demo", installedPath = Port(original),
                    files = new[] { Mod(original) }, fileHashes = new Dictionary<string, string> { [Mod(original)] = "fixture" } } }
            }));
            File.WriteAllText(Paths.SettingsFile, initialSettings);
            File.WriteAllBytes(Save(original), payload);
        }
        var installed = LauncherVI.Engine.LauncherInstalledBuilds.Find("demo", "1", "build");
        Require(installed?.Directory == Port(source) && installed.Extras!["pack"].Target == Path.Combine(Port(source), "extras"),
            "installed build and extras resolve under the active data folder");
        if (args[0] == "restored")
        {
            RequireData(Paths.SettingsFile, original, originalSettings, originalPayload, "restored original");
            RequireData(Settings(copy), copy, copySettings, copyPayload, "retained copy");
            Require(File.ReadAllBytes(ExtraSave(original, originalOnly)).SequenceEqual(originalPayload) &&
                !File.Exists(ExtraSave(original, copyOnly)), "original saves stayed separate");
            Require(File.ReadAllBytes(ExtraSave(copy, copyOnly)).SequenceEqual(copyPayload) &&
                !File.Exists(ExtraSave(copy, originalOnly)), "copy saves stayed separate");
            Console.WriteLine($"PASS: {args[1]} restored distinct saves, settings and Mod records");
            return;
        }

        RequireData(Paths.SettingsFile, source, rollback ? copiedSettings : initialSettings, payload, "startup");
        if (rollback)
        {
            using var originalPin = Pin(original);
            RequireData(Settings(original), original, initialSettings, payload, "retained original after move");
            File.WriteAllText(Settings(original), originalSettings);
            File.WriteAllBytes(Save(original), originalPayload);
            File.WriteAllBytes(ExtraSave(original, originalOnly), originalPayload);
            File.WriteAllText(Paths.SettingsFile, copySettings);
            File.WriteAllBytes(Save(copy), copyPayload);
            File.WriteAllBytes(ExtraSave(copy, copyOnly), copyPayload);
        }
        var policy = new McpFilePolicy([]);
        var plan = AiDataMigration.Prepare(source, rollback ? null : copy, rollback, policy, default);
        Require(plan.Target.Path == destination, "unexpected destination");
        using var pinned = AiDataMigration.PinAnchor(defaultRoot, source);
        AiDataMigration.Execute(plan, policy, () => Paths.DataDir == source, path =>
        {
            using var before = AiDataMigration.PinAnchor(defaultRoot, source);
            Paths.SetDataDir(path, copyExisting: false, deferUntilRestart: true);
            using var after = AiDataMigration.PinAnchor(defaultRoot, path);
        }, default);
        Require(Paths.DataDir == source && Paths.SettingsFile == Settings(source) &&
            !File.Exists(Path.Combine(copy, "data-root.txt")), "keep current session on its own root");
        if (!rollback)
        {
            var copiedBytes = Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories)
                .Where(path => !path.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase)).Sum(path => new FileInfo(path).Length);
            Require(plan.Bytes == copiedBytes, "estimated size includes the relocated records");
        }
        // Simulate a shutdown writer holding settings from the running process.
        File.WriteAllText(Paths.SettingsFile, rollback ? copySettings : initialSettings);
        RequireData(Settings(destination), destination, rollback ? originalSettings : copiedSettings,
            rollback ? originalPayload : payload, "shutdown preserves next startup");
        Console.WriteLine($"PASS: {args[1]} {args[0]} save slot, Mod registry and installed path");
    }
}
