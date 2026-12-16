using System.Diagnostics;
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

    // The caller owns the already-created empty directory and removes it after inspection.
    private static string ValidateTarget(string target)
    {
        if (target == Home) return Home;
        var path = McpLocalPath.Parse(target);
        const string prefix = "GTAVI-MigrationTest-";
        Require(path.Value[0] is 'D' or 'E' && path.Parts.Length == 1 &&
            path.Leaf.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(path.Leaf[prefix.Length..], "N", out _), "unsafe second-volume directory");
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

        const string settings = """{"profile":"鲸鲸"}""";
        static string Save(string root) => Path.Combine(root, "saves", "one.bin");
        byte[] payload = new byte[150_001];
        new Random(42).NextBytes(payload);
        if (args[0] == "move")
        {
            Directory.CreateDirectory(Path.Combine(original, "saves"));

            File.WriteAllText(Paths.SettingsFile, settings);
            File.WriteAllBytes(Save(original), payload);
        }
        Require(File.ReadAllText(Paths.SettingsFile) == settings && File.ReadAllBytes(Save(source)).SequenceEqual(payload),
            "startup settings and save");
        if (args[0] == "restored")
        {
            Require(File.ReadAllBytes(Save(copy)).SequenceEqual(payload) && File.ReadAllText(Path.Combine(copy, "later.txt")) == "later" && File.ReadAllText(Path.Combine(copy, "settings.json")) == settings,
                "rollback preserved separate data");
            return;
        }
        if (rollback)
        {
            using var later = McpWindowsFiles.Create(copyPin.Directory, "later.txt", directory: false);
            RandomAccess.Write(later.Handle, "later"u8, 0);
        }
        var policy = new McpFilePolicy([]);
        var plan = AiDataMigration.Prepare(source, rollback ? null : copy, rollback, policy, default);
        Require(plan.Target.Path == destination, "unexpected destination");
        using var pinned = AiDataMigration.PinAnchor(defaultRoot, source);
        AiDataMigration.Execute(plan, policy, () => Paths.DataDir == source, path =>
        {
            using var before = AiDataMigration.PinAnchor(defaultRoot, source);
            Paths.SetDataDir(path, copyExisting: false);
            using var after = AiDataMigration.PinAnchor(defaultRoot, path);
        }, default);
        Require(Paths.DataDir == destination && !File.Exists(Path.Combine(copy, "data-root.txt")), "switch");
    }
}
