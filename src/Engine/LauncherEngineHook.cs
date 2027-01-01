using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// EngineHook 3.3+ launch and prewarm contract (<c>enginehook-v1</c>).
/// Uses explicit <c>play</c> / <c>prewarm</c> subcommands against <c>game_scarlett_master.exe</c>,
/// isolates user data under <c>ENGINEHOOK_HOME</c>, forbids legacy <c>ENGINEHOOK_DATA_DIR</c>,
/// and checks the ~200 GB extra space requirement before first asset conversion.
/// </summary>
internal static class LauncherEngineHook
{
    internal const string ContractName = "enginehook-v1";
    internal static readonly Version MinimumVersion = new(2, 0, 0, 3);
    internal const long RequiredExtraSpaceBytes = 200L * 1024 * 1024 * 1024;
    internal const string HomeFolderName = "enginehook";
    internal const string HomeEnvVar = "ENGINEHOOK_HOME";
    internal const string CacheDirEnvVar = "ENGINEHOOK_CACHE_DIR";
    internal const string GameDirEnvVar = "ENGINEHOOK_GAME_DIR";
    internal const string DataDirEnvVar = "ENGINEHOOK_DATA_DIR";

    internal static readonly string[] CoreDependencies =
    [
        "D3D12/D3D12Core.dll",
        "D3D12/d3d12SDKLayers.dll",
        "dstorage.dll",
        "dstoragecore.dll",
        "amd_fidelityfx_loader_dx12.dll",
        "amd_fidelityfx_upscaler_dx12.dll",
        "licenses/EngineHook/LICENSE",
    ];

    internal static bool IsContract(RepositoryVersion? version) =>
        version is not null
        && string.Equals(version.Requirement.Contract, ContractName, StringComparison.Ordinal);

    internal static bool IsPreparation(PrecompilePlan? plan) =>
        plan?.Args is ["prewarm", { Length: > 0 }]
        && Path.GetFileName(plan.Exe).Equals("enginehook.exe", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDriverCacheRestart(IReadOnlyList<string>? outputLines) =>
        outputLines is not null
        && outputLines.Any(line => line.Contains("prewarm-driver-cache-new", StringComparison.OrdinalIgnoreCase));

    internal static string ResolveHomeDir(string dataDir) =>
        Path.Combine(dataDir, HomeFolderName);

    internal static string ResolveSavesDir(string homeDir, string titleId = "7952987A") =>
        Path.Combine(homeDir, "saves", titleId, "saves");

    internal static bool IsAssetGenerationDirName(string name)
    {
        if (string.Equals(name, "assets", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!name.StartsWith("assets-", StringComparison.OrdinalIgnoreCase) || name.Length != "assets-".Length + 16)
            return false;
        for (int i = "assets-".Length; i < name.Length; i++)
        {
            char c = name[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    internal static bool HasConvertedAssets(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir))
            return false;
        try
        {
            // Interrupted conversion can leave partial assets before the store is published.
            // Check both the primary generation (enginehook/assets) and converter-upgrade
            // side generations (enginehook/assets-<16hex>) for a non-empty store.manifest or complete.stamp.
            if (HasPublishedAssetFiles(cacheDir, "enginehook/assets"))
                return true;

            string ehDir = Path.Combine(Path.GetFullPath(cacheDir), "enginehook");
            if (!Directory.Exists(ehDir) || LauncherPaths.HasReparsePoint(Path.GetPathRoot(ehDir)!, ehDir))
                return false;

            foreach (string sub in Directory.EnumerateDirectories(ehDir))
            {
                string name = Path.GetFileName(sub);
                if (!string.Equals(name, "assets", StringComparison.OrdinalIgnoreCase)
                    && IsAssetGenerationDirName(name)
                    && HasPublishedAssetFiles(cacheDir, $"enginehook/{name}"))
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool HasPublishedAssetFiles(string cacheDir, string relativeDir) =>
        (LauncherPaths.TryResolveFileInside(cacheDir, relativeDir + "/store.manifest", out string manifest)
            && new FileInfo(manifest).Length > 0)
        || (LauncherPaths.TryResolveFileInside(cacheDir, relativeDir + "/complete.stamp", out string stamp)
            && new FileInfo(stamp).Length > 0);

    internal static bool TryGetAvailableFreeSpace(string path, out long availableBytes)
    {
        availableBytes = 0;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root))
                return false;
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return false;
            availableBytes = drive.AvailableFreeSpace;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or DriveNotFoundException)
        {
            return false;
        }
    }

    internal static bool CheckDiskSpace(string cacheDir, out long availableBytes,
        long requiredBytes = RequiredExtraSpaceBytes, long? availableBytesOverride = null)
    {
        if (HasConvertedAssets(cacheDir))
        {
            availableBytes = availableBytesOverride ?? 0;
            return true;
        }
        if (availableBytesOverride is { } forced)
        {
            availableBytes = forced;
            return forced >= requiredBytes;
        }
        if (!TryGetAvailableFreeSpace(cacheDir, out availableBytes))
            return true;
        return availableBytes >= requiredBytes;
    }

    internal static LaunchPlan? Launch(RepositoryVersion version, VersionContractContext context,
        bool applySidecars, out string error, long? availableCacheBytes = null)
    {
        var plan = LauncherVersionContract.BuildLaunchPlan(version, context, out error);
        if (plan is null || !Bind(context, version, plan.Exe, plan.Workdir, plan.Args, plan.Env,
                version.Launch.Environment, "play", applySidecars, availableCacheBytes, out error))
        {
            return null;
        }
        plan.Notes.Add("EngineHook 首次资产转换与着色器缓存需要约 200 GB 额外磁盘空间，游玩参数由 enginehook-settings.ini 管理。");
        return plan;
    }

    internal static PrecompilePlan? Precompile(RepositoryVersion version, VersionContractContext context,
        out string error, long? availableCacheBytes = null)
    {
        var plan = LauncherVersionContract.BuildPrecompilePlan(version, context, out error, applyPresets: false);
        if (plan is null)
            return null;
        var declaredEnv = version.ShaderCache.Precompile?.Environment
            ?? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>();
        return Bind(context, version, plan.Exe, plan.Workdir, plan.Args, plan.Env,
            declaredEnv, "prewarm", applySidecars: true, availableCacheBytes, out error)
            ? plan
            : null;
    }

    private static bool Bind(VersionContractContext context, RepositoryVersion version, string exe, string workdir,
        IReadOnlyList<string> args, Dictionary<string, string> env, IReadOnlyDictionary<string, string> declaredEnv,
        string command, bool applySidecars, long? availableCacheBytes, out string error)
    {
        error = string.Empty;
        var words = context.Text;
        try
        {
            string root = FullDirectory(context.InstallDir, words);
            if (!string.Equals(version.Executable?.EntryPoint, "enginehook.exe", StringComparison.OrdinalIgnoreCase)
                || !SamePath(root, workdir) || !SamePath(Path.Combine(root, "enginehook.exe"), exe))
            {
                throw new IOException(words.MissingContract + $" (enginehook.exe {command})");
            }

            if (declaredEnv.Keys.Any(k => string.Equals(k, DataDirEnvVar, StringComparison.OrdinalIgnoreCase))
                || env.Keys.Any(k => string.Equals(k, DataDirEnvVar, StringComparison.OrdinalIgnoreCase)))
            {
                throw new IOException(words.EngineHookHome);
            }

            foreach (string file in CoreDependencies.Prepend("enginehook.exe"))
            {
                if (!LauncherPaths.TryResolveFileInside(root, file, out var path) || new FileInfo(path).Length == 0)
                    throw new IOException(words.MissingFile("EngineHook", file));
            }

            string game = FullDirectory(context.GameDir, words);
            string title = Path.Combine(game, "game_scarlett_master.exe");
            if (!File.Exists(title))
                throw new IOException(words.MissingGame);

            if (args.Count != 2 || !string.Equals(args[0], command, StringComparison.Ordinal) || !SamePath(title, args[1]))
                throw new IOException(words.MissingContract + $" (enginehook.exe {command} game_scarlett_master.exe)");
            if (args is List<string> mutableArgs)
                mutableArgs[1] = title;

            string data = FullDirectory(context.DataDir, words);
            string home = FullDirectory(ResolveHomeDir(data), words);
            string cache = FullDirectory(context.CacheDir, words);

            if (Overlap(game, home) || Overlap(game, cache))
                throw new IOException(words.EngineHookOverlap);
            if (Overlap(home, cache))
                throw new IOException(words.Pick("数据目录与缓存目录必须分开。", "資料目錄與快取目錄必須分開。",
                    "Choose separate data and cache folders.", "データとキャッシュには別々のフォルダーを指定してください。")
                    + " (ENGINEHOOK_HOME / ENGINEHOOK_CACHE_DIR)");
            if (Overlap(root, game) || Overlap(root, home) || Overlap(root, cache))
                throw new IOException(words.Pick("EngineHook 的程序、游戏、数据与缓存目录必须分开。",
                    "EngineHook 的程式、遊戲、資料與快取目錄必須分開。",
                    "Use separate folders for EngineHook, the game, data and cache.",
                    "EngineHook、ゲーム、データ、キャッシュには別々のフォルダーを指定してください。"));

            if (applySidecars || availableCacheBytes.HasValue)
            {
                if (!CheckDiskSpace(cache, out long available, RequiredExtraSpaceBytes, availableCacheBytes))
                {
                    double availGb = available / (1024.0 * 1024 * 1024);
                    throw new IOException(words.EngineHookSpace + " " +
                        words.Pick("可用空间", "可用空間", "Available space", "空き容量") + $" {availGb:F1} GB");
                }
            }

            env[HomeEnvVar] = home;
            env[CacheDirEnvVar] = cache;
            env[GameDirEnvVar] = game;
            env.Remove(DataDirEnvVar);

            if (applySidecars)
            {
                Directory.CreateDirectory(home);
                Directory.CreateDirectory(cache);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = words.Pick("EngineHook 目录或环境准备失败", "EngineHook 目錄或環境準備失敗",
                "EngineHook setup failed", "EngineHook の準備に失敗しました") + " · " + ex.Message;
            return false;
        }
    }

    private static string FullDirectory(string value, PrecompileText words)
    {
        if (!Path.IsPathFullyQualified(value) || value.Contains('\r') || value.Contains('\n'))
            throw new IOException(words.AbsoluteDirectory);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (LauncherPaths.HasReparsePoint(Path.GetPathRoot(full)!, full))
            throw new IOException(words.LinkedDirectory);
        return full;
    }

    private static bool SamePath(string expected, string value) =>
        Path.IsPathFullyQualified(value) && string.Equals(expected,
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)), StringComparison.OrdinalIgnoreCase);

    private static bool Overlap(string first, string second) =>
        LauncherPaths.IsInside(first, second) || LauncherPaths.IsInside(second, first);
}
