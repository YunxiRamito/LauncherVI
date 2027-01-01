using System.Text.Json.Nodes;
using LauncherVI.Engine;

internal static class EngineHookChecks
{
    private const string Repo = "SavageCore/EngineHook";
    private const long PlentyBytes = 250L * 1024 * 1024 * 1024;
    private const long TooLittleBytes = 80L * 1024 * 1024 * 1024;

    internal static void Run(string root, Action<bool, string> check, string? catalogFile)
    {
        var context = new VersionContractContext
        {
            InstallDir = Path.Combine(root, "data", "ports", "EngineHook & 3.3"),
            GameDir = Path.Combine(root, "自有游戏 (D) & !"),
            GameExe = Path.Combine(root, "自有游戏 (D) & !", "game_scarlett_master.exe"),
            DataDir = Path.Combine(root, "data"),
            CacheDir = Path.Combine(root, "cache", "EngineHook"),
        };

        var version = catalogFile is null ? Fixture("play", "prewarm") : ReadCatalog(catalogFile, context, check);
        check(LauncherVersionContract.RequiredPrecompileError(version, Repo, version.Name, default) == null &&
            LauncherVersionContract.RequiredPrecompileError(null, Repo, "3.3", default) != null &&
            LauncherVersionContract.RequiredPrecompileError(null, "kodachromez/nerr-kodachrome", "7.0", default) != null &&
            LauncherVersionContract.RequiredPrecompileError(null, "owner/legacy", "1.0", default) == null,
            "missing native contracts block launch while optional adapters retain their fallback");
        var invalidRequired = new RepositoryVersion
        {
            ShaderCache = new() { Supported = true, Precompile = new() { RequireBeforeLaunch = true } }
        };
        check(LauncherVersionContract.RequiredPrecompileError(invalidRequired, "owner/required", "1.0", default) != null,
            "a required plan without an entry point cannot silently skip preparation");
        string entry = Path.Combine(context.InstallDir, "enginehook.exe");
        string title = Path.Combine(context.GameDir, "game_scarlett_master.exe");
        string home = LauncherEngineHook.ResolveHomeDir(context.DataDir);

        check(LauncherPortRegistry.IsEngineHook(Repo)
            && LauncherPortRegistry.IsEngineHook("other/EngineHook")
            && !LauncherPortRegistry.IsEngineHook("skuza-oss/vodka")
            && LauncherPortRegistry.UsesEngineHookSaveLayout(Repo)
            && LauncherPortRegistry.KnownProcessNames.Contains("enginehook"),
            "port registry recognizes EngineHook");
        check(!LauncherPortRegistry.UsesVersionIsolatedCache(Repo, "perPort")
            && LauncherPortRegistry.UsesVersionIsolatedCache("owner/larp", "perPort")
            && !LauncherPortRegistry.UsesVersionIsolatedCache("owner/larp", "shared"),
            "only EngineHook opts out of version isolation when perPort is selected");

        var profile = LauncherPortProfiles.ResolveForRepo(Repo, version);
        check(profile is { Id: "enginehook" }
            && profile.Description("zh-CN").StartsWith("需要约 200 GB", StringComparison.Ordinal)
            && profile.Description("en").StartsWith("Requires ~200 GB", StringComparison.Ordinal),
            "enginehook profile resolves and leads with 200 GB space requirement");

        string iniPath = LauncherPortIniStore.ResolveSettingsIniPath(profile!, context.DataDir, context.InstallDir);
        check(iniPath == Path.Combine(context.DataDir, "enginehook", "enginehook-settings.ini"),
            "enginehook settings.ini lives inside ENGINEHOOK_HOME");

        var doc = new PortIniDocument(" = ");
        doc.SetOrElide("", "internal_resolution", "1440p");
        doc.SetOrElide("", "upscaler", "fsr");
        doc.SetOrElide("", "console_profile", "series-x");
        check(LauncherPortIniStore.SaveSettings(profile!, doc, out string iniErr, context.DataDir, context.InstallDir)
            && File.ReadAllText(iniPath).Contains("internal_resolution = 1440p", StringComparison.Ordinal)
            && !File.ReadAllText(iniPath).Contains('[', StringComparison.Ordinal),
            "enginehook settings.ini saves sectionless key = value lines: " + iniErr);
        File.Delete(iniPath);

        foreach (string rel in LauncherEngineHook.CoreDependencies.Prepend("enginehook.exe"))
        {
            string file = Path.Combine(context.InstallDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "fixture");
        }

        check(!LauncherNvidiaProfile.IsCandidatePort(Repo, entry), "never probe nv-profile on enginehook.exe");
        check(LauncherEngineHook.Launch(version, context, true, out _, PlentyBytes) is null,
            "missing game_scarlett_master.exe blocks launch");

        Directory.CreateDirectory(context.GameDir);
        File.WriteAllText(title, "fixture");

        // Preview mode works without writing folders when disk space is ample.
        var preview = LauncherEngineHook.Launch(version, context, applySidecars: false, out string error, PlentyBytes);
        check(preview is not null
            && preview.Exe == entry
            && preview.Workdir == context.InstallDir
            && preview.Args.SequenceEqual(["play", title])
            && preview.Env[LauncherEngineHook.HomeEnvVar] == home
            && preview.Env[LauncherEngineHook.CacheDirEnvVar] == context.CacheDir
            && preview.Env[LauncherEngineHook.GameDirEnvVar] == context.GameDir
            && !preview.Env.ContainsKey(LauncherEngineHook.DataDirEnvVar)
            && !Directory.Exists(context.CacheDir),
            "preview launch builds exact play plan without ENGINEHOOK_DATA_DIR: " + error);

        // First conversion with < 200 GiB free is blocked clearly.
        check(LauncherEngineHook.Launch(version, context, true, out string lowSpaceErr, TooLittleBytes) is null
            && lowSpaceErr.Contains("200 GB", StringComparison.Ordinal),
            "first launch blocks when free cache disk space is below 200 GB");
        check(LauncherEngineHook.Precompile(version, context, out string lowPrewarmErr, TooLittleBytes) is null
            && lowPrewarmErr.Contains("200 GB", StringComparison.Ordinal),
            "first prewarm blocks when free cache disk space is below 200 GB");

        // Forbidden ENGINEHOOK_DATA_DIR declared in contract is rejected.
        var badDataDir = Fixture("play", "prewarm", injectDataDir: true);
        check(LauncherEngineHook.Launch(badDataDir, context, true, out string badDataErr, PlentyBytes) is null
            && badDataErr.Contains("ENGINEHOOK_DATA_DIR", StringComparison.Ordinal),
            "contract declaring ENGINEHOOK_DATA_DIR is rejected");

        // Reject illegal nesting (cache inside gameDir, home inside cache).
        var nestedInGame = new VersionContractContext
        {
            InstallDir = context.InstallDir,
            GameDir = context.GameDir,
            GameExe = context.GameExe,
            DataDir = context.DataDir,
            CacheDir = Path.Combine(context.GameDir, "cache"),
        };
        check(LauncherEngineHook.Precompile(version, nestedInGame, out _, PlentyBytes) is null,
            "reject cache inside game directory");

        var homeInsideCache = new VersionContractContext
        {
            InstallDir = context.InstallDir,
            GameDir = context.GameDir,
            GameExe = context.GameExe,
            DataDir = context.DataDir,
            CacheDir = context.DataDir,
        };
        check(LauncherEngineHook.Precompile(version, homeInsideCache, out _, PlentyBytes) is null,
            "reject ENGINEHOOK_HOME inside ENGINEHOOK_CACHE_DIR");

        foreach (var (language, disk, catalog) in new[]
        {
            ("zh-CN", "磁盘空间不足", "刷新仓库目录"),
            ("zh-Hant", "磁碟空間不足", "重新整理儲存庫目錄"),
            ("en", "cache drive", "Refresh the repository catalog"),
            ("ja", "空き容量", "リポジトリ一覧")
        })
        {
            var localized = new VersionContractContext
            {
                InstallDir = context.InstallDir, GameDir = context.GameDir, GameExe = context.GameExe,
                DataDir = context.DataDir, CacheDir = context.CacheDir, Text = new(language)
            };
            check(LauncherEngineHook.Precompile(version, localized, out string explanation, TooLittleBytes) is null &&
                explanation.Contains(disk) && explanation.Contains("200 GB") &&
                LauncherVersionContract.RequiredPrecompileError(null, Repo, "3.3", localized.Text)?.Contains(catalog) == true,
                "localized space and missing-contract errors " + language);
        }

        // Valid prewarm + launch create home & cache cleanly.
        var prewarm = LauncherEngineHook.Precompile(version, context, out error, PlentyBytes);
        check(prewarm is not null
            && LauncherEngineHook.IsPreparation(prewarm)
            && prewarm.Exe == entry
            && prewarm.Workdir == context.InstallDir
            && prewarm.Args.SequenceEqual(["prewarm", title])
            && prewarm.Env[LauncherEngineHook.HomeEnvVar] == home
            && prewarm.Env[LauncherEngineHook.CacheDirEnvVar] == context.CacheDir
            && !prewarm.Env.ContainsKey(LauncherEngineHook.DataDirEnvVar)
            && Directory.Exists(home)
            && Directory.Exists(context.CacheDir),
            "precompile builds exact prewarm plan without ENGINEHOOK_DATA_DIR: " + error);

        check(!LauncherEngineHook.IsPreparation(new PrecompilePlan { Exe = "larp.exe", Args = ["prewarm", title] })
            && !LauncherEngineHook.IsPreparation(new PrecompilePlan { Exe = entry, Args = ["play", title] }),
            "IsPreparation matches only enginehook.exe prewarm <exe>");

        check(LauncherEngineHook.IsDriverCacheRestart(["[prewarm-driver-cache-new] driver cache created"])
            && !LauncherEngineHook.IsDriverCacheRestart(["pipelines        100 / 200"]),
            "driver cache restart signal detected");

        // Once converted assets exist, low remaining free space does not block subsequent launches or resumes.
        string manifestPath = Path.Combine(context.CacheDir, "enginehook", "assets", "store.manifest");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath + ".part", "incomplete");
        check(!LauncherEngineHook.CheckDiskSpace(context.CacheDir, out _, availableBytesOverride: TooLittleBytes),
            "conversion debris cannot bypass the first-launch space check");
        File.WriteAllText(manifestPath, "");
        check(!LauncherEngineHook.HasConvertedAssets(context.CacheDir), "empty store manifest is incomplete");
        File.WriteAllText(manifestPath, "converted");
        check(LauncherEngineHook.HasConvertedAssets(context.CacheDir), "converted store.manifest detected");
        var postConvertLaunch = LauncherEngineHook.Launch(version, context, true, out error, TooLittleBytes);
        check(postConvertLaunch is not null, "converted assets allow launching even with <200 GB remaining: " + error);

        // Converter-upgrade side generation (enginehook/assets-<16hex>) is also recognized after primary assets eviction.
        Directory.Delete(Path.GetDirectoryName(manifestPath)!, recursive: true);
        string sideGenDir = Path.Combine(context.CacheDir, "enginehook", "assets-0123456789abcdef");
        Directory.CreateDirectory(sideGenDir);
        check(!LauncherEngineHook.HasConvertedAssets(context.CacheDir), "empty side generation is not ready");
        File.WriteAllText(Path.Combine(sideGenDir, "complete.stamp"), "");
        string malformed = Directory.CreateDirectory(sideGenDir + "f").FullName;
        File.WriteAllText(Path.Combine(malformed, "store.manifest"), "unrelated");
        check(!LauncherEngineHook.CheckDiskSpace(context.CacheDir, out _, availableBytesOverride: TooLittleBytes),
            "empty stamp and unrelated generations cannot bypass first-launch space checks");
        File.WriteAllText(Path.Combine(sideGenDir, "complete.stamp"), "ok");
        check(LauncherEngineHook.HasConvertedAssets(context.CacheDir), "side generation complete.stamp detected");
        check(LauncherEngineHook.Precompile(version, context, out error, TooLittleBytes) is not null,
            "valid side generation permits resuming prewarm on a low-space drive: " + error);
        check(!LauncherEngineHook.IsAssetGenerationDirName("assets-nothex12345678")
            && !LauncherEngineHook.IsAssetGenerationDirName("assets-1234")
            && LauncherEngineHook.IsAssetGenerationDirName("assets")
            && LauncherEngineHook.IsAssetGenerationDirName("assets-0123456789abcdef"),
            "generation folder naming follows enginehook-cache rules");

        // Missing required DLL blocks launch cleanly.
        File.Delete(Path.Combine(context.InstallDir, "dstorage.dll"));
        check(LauncherEngineHook.Launch(version, context, true, out error, PlentyBytes) is null
            && error.Contains("dstorage.dll", StringComparison.Ordinal),
            "missing required runtime DLL blocks launch");
        check(LauncherEngineHook.Precompile(version, context, out error, PlentyBytes) is null
            && error.Contains("dstorage.dll", StringComparison.Ordinal),
            "reusable assets do not bypass required prewarm dependencies");
    }

    private static RepositoryVersion Fixture(string launchVerb, string prewarmVerb, bool injectDataDir = false)
    {
        var launchEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LauncherEngineHook.HomeEnvVar] = "{dataDir}/enginehook",
            [LauncherEngineHook.GameDirEnvVar] = "{gameDir}",
        };
        var prewarmEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LauncherEngineHook.HomeEnvVar] = "{dataDir}/enginehook",
            [LauncherEngineHook.GameDirEnvVar] = "{gameDir}",
        };
        if (injectDataDir)
            launchEnv[LauncherEngineHook.DataDirEnvVar] = "{dataDir}/data";

        return new RepositoryVersion
        {
            Name = "3.3",
            Requirement = new RepositoryLaunchRequirement("2.0.0.3", LauncherEngineHook.ContractName, true),
            Executable = new RepositoryBuildAsset { EntryPoint = "enginehook.exe" },
            Launch = new RepositoryLaunchSpec
            {
                Executable = "{installDir}/enginehook.exe",
                WorkingDirectory = "{installDir}",
                Arguments = [launchVerb, "{gameDir}/game_scarlett_master.exe"],
                Environment = launchEnv,
            },
            ShaderCache = new RepositoryShaderCache
            {
                Supported = true,
                EnvironmentVariable = LauncherEngineHook.CacheDirEnvVar,
                DefaultPath = "{cacheDir}",
                Precompile = new RepositoryPrecompileSpec
                {
                    WorkingDirectory = "{installDir}",
                    Arguments = [prewarmVerb, "{gameDir}/game_scarlett_master.exe"],
                    Environment = prewarmEnv,
                    RequireBeforeLaunch = true,
                },
            },
        };
    }

    private static RepositoryVersion ReadCatalog(string file, VersionContractContext context, Action<bool, string> check)
    {
        var repo = RepositoryCatalog.Parse(File.ReadAllText(file)).Find(Repo)
            ?? throw new InvalidDataException("Missing EngineHook repo");
        var current = repo.Versions.Single(v => v.Name == "3.3");

        check(current.IsLauncherCompatible
            && current.Requirement.Contract == LauncherEngineHook.ContractName
            && current.MinLauncherVersion == "2.0.0.3"
            && !RepositoryLaunchRequirement.Read(Repo, current.ContractSource!.Value.Version, new Version(2, 0, 0, 2)).Allowed
            && RepositoryLaunchRequirement.Read(Repo, current.ContractSource!.Value.Version, new Version(2, 0, 0, 3)).Allowed,
            "enginehook-v1 contract gated at 2.0.0.3");

        check(repo.Description("zh-CN").Contains("200", StringComparison.Ordinal)
            && repo.Description("en").Contains("200", StringComparison.Ordinal),
            "catalog description opens with 200 GB space requirement");

        check(current.Builds.Count == 2
            && current.Builds.All(b => b.Vendors.SequenceEqual(["AMD"]))
            && current.Builds.Select(b => b.Id).OrderBy(x => x).SequenceEqual(["amd-ags", "amd-standard"]),
            "catalog ships AMD AGS + AMD Standard builds only");

        check(!current.InvalidRequiredExtras && current.ShaderCache.Supported
            && current.Executable?.EntryPoint == "enginehook.exe",
            "valid EngineHook executable & shader cache declaration");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extra in current.Extras.Where(x => x.Required))
        {
            string target = LauncherVersionContract.Expand(extra.Target, context);
            if (extra.Source is not { Kind: "files" } source)
                throw new InvalidDataException("EngineHook requires a per-file manifest");
            foreach (var item in source.Files)
            {
                string path = Path.GetFullPath(Path.Combine(target, source.Dir, item.Dir, item.FileName));
                string relative = Path.GetRelativePath(context.InstallDir, path).Replace('\\', '/');
                check(LauncherPaths.IsInside(context.InstallDir, path) && paths.Add(relative)
                    && item.Sha256.Length == 64 && item.SizeBytes > 0, "valid manifest path: " + relative);
            }
        }
        check(LauncherEngineHook.CoreDependencies.Append("amd_ags_x64.dll").All(paths.Contains),
            "all core runtime DLLs and licenses included in required manifest");
        return current;
    }
}
