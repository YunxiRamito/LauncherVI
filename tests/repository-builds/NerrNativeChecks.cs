using LauncherVI.Engine;

internal static class NerrNativeChecks
{
    private const string Repo = "kodachromez/nerr-kodachrome";

    internal static void Run(string root, Action<bool, string> check, string? catalogFile)
    {
        var context = new VersionContractContext
        {
            InstallDir = Path.Combine(root, "data", "ports", "Nerr & 7.1"),
            GameDir = Path.Combine(root, "自有游戏 (D) & !"),
            DataDir = Path.Combine(root, "data"),
            CacheDir = Path.Combine(root, "data", "cache", "Nerr"),
        };
        var version = catalogFile is null ? Fixture("--play") : ReadCatalog(catalogFile, context, check);
        string runtime = Path.Combine(context.InstallDir, "runtime");
        string game = Path.Combine(runtime, "game-dir.txt");
        string data = Path.Combine(runtime, "data-dir.txt");
        string cache = Path.Combine(runtime, "cache-dir.txt");
        string nativeCache = Path.Combine(context.CacheDir, "nerr-native");
        string entry = Path.Combine(context.InstallDir, "Nerr.exe");
        string title = Path.Combine(context.GameDir, "game_scarlett_master.exe");

        check(LauncherPortRegistry.IsNerrNative(Repo, version.Name)
            && LauncherPortRegistry.IsNerrNative(Repo, "v7.1.2")
            && !LauncherPortRegistry.IsNerrNative(Repo, "6.0.1")
            && !LauncherPortRegistry.IsNerrNative(Repo, "17.1")
            && !LauncherPortRegistry.IsNerrNative("other/nerr-kodachrome", "7.1"), "route by repo and native major");
        check(LauncherPortProfiles.ResolveForRepo(Repo, [], version, new RepositoryRecord
            { LaunchProfileJson = """{"id":"nerr-54","pages":[]}""" }) is null, "do not inherit 6.x settings");
        foreach (var path in LauncherNerrNative.Dependencies.Prepend("Nerr.exe"))
        {
            string file = Path.Combine(context.InstallDir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "fixture");
        }
        check(!LauncherNvidiaProfile.IsCandidatePort(Repo, entry), "never launch desktop Nerr for nv-profile");
        check(LauncherNerrNative.Launch(version, context, true, out _) is null && !File.Exists(game), "missing game blocks launch");
        Directory.CreateDirectory(context.GameDir);
        File.WriteAllText(title, "fixture");
        var preview = LauncherNerrNative.Launch(version, context, false, out var error);
        check(preview?.Args is ["--play"] && preview.Exe == entry && !File.Exists(game)
            && !Directory.Exists(nativeCache), "preview has no side effects: " + error);
        check(LauncherNerrNative.Launch(Fixture("run"), context, true, out _) is null && !File.Exists(game),
            "reject the classic command");
        File.WriteAllText(cache, Path.Combine(root, "other"));
        check(LauncherNerrNative.Precompile(version, context, out _) is null && !File.Exists(game)
            && !File.Exists(data) && File.ReadAllText(cache) == Path.Combine(root, "other"), "preserve conflicting paths");
        File.Delete(cache);
        Directory.CreateDirectory(data);
        check(LauncherNerrNative.Launch(version, context, true, out _) is null && !File.Exists(game),
            "directory cannot replace a pointer");
        Directory.Delete(data);
        // Keep both ends inside the fixture and remove the link before the test root is cleaned.
        string other = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
        Directory.CreateDirectory(context.CacheDir);
        bool linked = false;
        try
        {
            try
            {
                Directory.CreateSymbolicLink(nativeCache, other);
                linked = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Console.WriteLine($"Skipping cache-link fixture: {ex.GetType().Name} (0x{ex.HResult:X8}).");
            }
            if (linked)
                check(LauncherNerrNative.Precompile(version, context, out _) is null && !File.Exists(game)
                    && !Directory.EnumerateFileSystemEntries(other).Any(), "reject a redirected cache folder before writing");
        }
        finally { if (linked) Directory.Delete(nativeCache); }
        File.WriteAllText(data, context.DataDir); // Keep a valid user choice byte for byte.
        var prepare = LauncherNerrNative.Precompile(version, context, out error);
        check(prepare?.Args is ["--prepare"] && prepare.Exe == entry && prepare.Workdir == context.InstallDir
            && Path.GetFullPath(prepare.CacheDir) == nativeCache, "prepare via Nerr.exe: " + error);
        check(LauncherNerrNative.IsPreparation(prepare)
            && !LauncherNerrNative.IsPreparation(new PrecompilePlan { Exe = "larp.exe", Args = ["--prepare"] })
            && !LauncherNerrNative.IsPreparation(new PrecompilePlan { Exe = "Nerr.exe", Args = ["precompile"] }),
            "native preparation is identified by entry point and exact switch");
        var play = LauncherNerrNative.Launch(version, context, true, out error);
        check(play?.Args is ["--play"] && play.Workdir == context.InstallDir && play.Exe == entry,
            "launch via the same entry point: " + error);
        check(play?.Env["NERR_DATA_DIR"] == context.DataDir, "save sync uses the shared title folder");
        string engine = Path.Combine(runtime, "bin", "larp.exe");
        File.WriteAllText(engine, "generated by upstream at first launch");
        check(LauncherNerrNative.IsGameImage(context.InstallDir, engine, true)
            && !LauncherNerrNative.IsGameImage(context.InstallDir, engine, false)
            && !LauncherNerrNative.IsGameImage(context.InstallDir, Path.Combine(root, "larp.exe"), true)
            && !LauncherNerrNative.IsGameImage(context.InstallDir, entry, true),
            "only the current Nerr child with the exact generated image qualifies");
        check(File.Exists(game) && File.ReadAllText(game).Trim() == context.GameDir
            && File.ReadAllText(data) == context.DataDir && File.Exists(cache)
            && File.ReadAllText(cache).Trim() == nativeCache, "UTF-8 paths, shared saves, independent cache");
        File.Delete(Path.Combine(runtime, "bin", "hustler_game.dll"));
        check(LauncherNerrNative.Launch(version, context, true, out error) is null
            && error.Contains("hustler_game.dll"), "missing runtime blocks launch");
    }

    private static RepositoryVersion Fixture(string action) => new()
    {
        Name = "7.1", Executable = new() { EntryPoint = "Nerr.exe" },
        Launch = new() { Executable = "{installDir}/Nerr.exe", WorkingDirectory = "{installDir}", Arguments = [action] },
        ShaderCache = new()
        {
            Supported = true, DefaultPath = "{cacheDir}/nerr-native",
            Precompile = new() { WorkingDirectory = "{installDir}", Arguments = ["--prepare"] },
        },
    };

    private static RepositoryVersion ReadCatalog(string file, VersionContractContext context, Action<bool, string> check)
    {
        var repo = RepositoryCatalog.Parse(File.ReadAllText(file)).Find(Repo)
            ?? throw new InvalidDataException("Missing Nerr repo");
        var old = repo.Versions.Single(v => v.Name == "6.0.1");
        var current = repo.Versions.Single(v => v.Name == "7.1");
        check(current.IsLauncherCompatible && old.IsLauncherCompatible &&
            current.Requirement.Contract == "nerr-native-v1" && current.MinLauncherVersion == "1.1.0.1" &&
            !RepositoryLaunchRequirement.Read(Repo, current.ContractSource!.Value.Version, new Version(1, 1, 0, 0)).Allowed,
            "native contract is gated, 6.0.1 stays available");
        check(!LauncherPortRegistry.IsNerrNative(Repo, old.Name)
            && old.Launch.Arguments.FirstOrDefault() == "run"
            && old.ShaderCache.Precompile?.Arguments.FirstOrDefault() == "precompile"
            && old.Executable?.EntryPoint == "larp.exe", "6.0.1 still uses larp.exe run and precompile");
        check(!current.InvalidRequiredExtras && current.ShaderCache.Supported
            && current.Executable?.EntryPoint == "Nerr.exe", "native executable & shader contract");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extra in current.Extras.Where(x => x.Required))
        {
            string target = LauncherVersionContract.Expand(extra.Target, context);
            if (extra.Source is not { Kind: "files" } source)
                throw new InvalidDataException("Nerr requires a per-file manifest");
            foreach (var item in source.Files)
            {
                string path = Path.GetFullPath(Path.Combine(target, source.Dir, item.Dir, item.FileName));
                string relative = Path.GetRelativePath(context.InstallDir, path).Replace('\\', '/');
                check(LauncherPaths.IsInside(context.InstallDir, path) && paths.Add(relative)
                    && item.Sha256.Length == 64 && item.SizeBytes > 0, "valid manifest path: " + relative);
            }
        }
        check(LauncherNerrNative.Dependencies.All(paths.Contains), "runtime and UI files retained");
        check(!new[] { "Nerr.exe", "runtime/game-dir.txt", "runtime/cache-dir.txt", "runtime/data-dir.txt",
            "runtime/bin/larp.exe", "runtime/bin/render.pack", "runtime/bin/render.pipelines" }.Any(paths.Contains),
            "manifest does not replace user or generated files");
        return current;
    }
}
