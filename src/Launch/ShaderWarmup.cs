using System.Globalization;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record ShaderWarmup(PrecompilePlan? Contract)
{
    internal static bool RequiresContract(RepositoryVersion? version, InstalledPort installed) =>
        LauncherVersionContract.RequiresPrecompileContract(version, installed.Repo, installed.Version);

    internal static ShaderWarmup? Prepare(LauncherJob job, LauncherAdapter? adapter, LauncherSettings settings,
        InstalledPort installed, RepositoryVersion? version, RepositoryCatalog? catalog,
        GameDirectoryAccess gamePaths, LaunchSettingsWrites writes, out string? caption, out string? blockError)
    {
        string repo = installed.Repo;
        caption = null;
        var words = PrecompileText.FromSettings(settings.Ui.Language);
        blockError = LauncherVersionContract.RequiredPrecompileError(version, repo, installed.Version, words);
        if (blockError != null) return null;
        bool required = RequiresContract(version, installed);
        if (required && version != null && (LauncherVersionContract.PrecompileNeedsGamePath(version)
            || LauncherPortRegistry.IsNerrNative(repo, installed.Version)) && !gamePaths.GameReady())
        {
            blockError = words.GameDirectoryRequired;
            return null;
        }
        // 没有游戏目录就没法预热：契约里的 {gameDir} 会展开成空串，参数变成
        // `preload --all`，端口立刻报「no paths given and none configured」然后退出 0。
        // 那样既没预热、又会被当成「已完成」，用户看到的就是「一闪就显示可游玩」。
        // 只对**真的引用了游戏路径**的端口这么判：不需要外部游戏的端口照样预热，
        // 不能因为用户没配游戏目录就把一件本来能做的事跳过（issue #39 复现步骤第 4 条）。
        PrecompilePlan? contract = null;
        if (version is not null && version.ShaderCache.Supported && version.ShaderCache.Precompile is not null)
        {
            contract = LauncherLaunch.BuildContractPrecompilePlan(version, settings, installed, adapter, catalog,
                out string contractError);
            if (contract is null && contractError.Length > 0)
                job.Log("预编译契约不可用：" + contractError, "warn");
            // A failed required plan must not fall through to the missing-directory or adapter fallback.
            if (contract is null && required)
            {
                blockError = contractError.Length > 0 ? contractError : words.MissingContract;
                return null;
            }
        }

        // 这份预编译契约到底要不要游戏路径：契约里写了 {gameExe}/{gameDir} 才需要。
        // 拿不到契约（走适配器兜底）时按老规矩保守处理 —— 适配器模板里的占位符到这一步已经被
        // 展开掉了，没法再判断一次。
        bool warmupNeedsGame = contract is not null
            ? version is not null && LauncherVersionContract.PrecompileNeedsGamePath(version)
            : true;
        if (warmupNeedsGame && !gamePaths.GameReady())
        {
            if (required)
            {
                blockError = words.GameDirectoryRequired;
                return null;
            }
            job.Log("未设置游戏目录，跳过着色器预热（在「设置 → 游戏目录」里指定后会自动补上）", "warn");
            caption = words.Pick("未设置游戏目录，跳过着色器预热", "未設定遊戲目錄，略過著色器預熱",
                "Shader warm-up skipped. No game folder is selected.", "ゲームフォルダーが未設定のため、シェーダーの準備をスキップしました。");
            // 这里不能算「已就绪」：ShadersReady 保持 false，状态行因此显示「着色器未预热（缺游戏目录）」。
            return null;
        }

        if (contract is null)
        {
            if (adapter is null || version?.AllowsAdapterPrecompile == false ||
                LauncherPortRegistry.IsNerrNative(repo, installed.Version) ||
                LauncherPortRegistry.IsEngineHook(repo))
            {
                // 注意：这里不能标记「已编译」。
                // 拿不到契约通常不是因为「这个仓库本来就没有预热」，而是仓库目录还没拉到、
                // 或者刚发布的版本还不在目录快照里。以前在这里 MarkShaderCompiled，
                // 结果是一次临时的目录/网络问题会把预热永久关掉 —— 群友遇到的就是
                // 第一次启动没预热直接进游戏，之后再也没补。
                job.Log(version is null
                    ? $"仓库目录里还查不到 {repo} {installed.Version} 的契约，本次跳过着色器预热（下次启动会重试）"
                    : "该仓库这一个版本没有声明 shaderCache.precompile，本次跳过着色器预热（下次启动会重试）", "warn");
                // 版本在目录里、但 supported=false 且没有预编译契约 —— 这是「这个仓库本来就不需要预热」，
                // 不是临时故障（mandy 那种）。必须记下来，否则已编译标记永远写不进，
                // 启动按钮就永远停在「编译着色器」，点了也只跳过，进不去游戏。
                if (version is not null && !version.ShaderCache.Supported)
                {
                    if (writes.SetPrecompileUnsupported(settings, repo, installed.Version, true))
                        job.Log("该版本声明不支持着色器缓存，已记为「无需预热」，后续启动直接进游戏");
                    else
                        job.Log("无法保存预编译支持状态，下次启动将重新检查", "warn");
                }
                return null;
            }

            var support = LauncherPrecompile.Support(adapter);
            if (!support.Supported)
            {
                job.Log(support.Reason + "（本次跳过着色器预热）", "warn");
                return null;
            }
        }

        return new(contract);
    }

    internal async Task<LauncherPrecompile.PrecompileRunResult> RunAsync(LauncherJob job, LauncherAdapter? adapter,
        LauncherSettings settings, InstalledPort installed, DateTime stageStartedAt, GameDirectoryAccess gamePaths,
        PrecompileCommit completion, IProgress<PrecompileProgress> progress, ShaderSession session, CancellationToken token)
    {
        string repo = installed.Repo;
        var contract = Contract;
        bool showConsole = settings.Ui.LogMode;
        string targetCacheDir = contract is not null && contract.CacheDir.Length > 0
            ? contract.CacheDir
            : LauncherPrecompile.PortCacheDir(settings, repo);
        // 开跑前先打未完成标记：中途取消或崩溃会把它留在磁盘上，避免半成品被当成「已完成」。
        session.Check();
        LauncherPipelineWarmup.MarkIncomplete(targetCacheDir,
            shaders: !settings.ShadersUsable(repo, installed.Version),
            pipelines: true);
        // 第三项曾经是 CacheDir，被当成退出码打进日志（"预编译进程退出码 C:\…\home\cache"），
        // 现场只能猜那一趟到底跑没跑。真正的退出码在第四项里。
        var precompileResult = contract is not null
            ? await LauncherPrecompile.RunPlanAsync(job, contract, token, progress, showConsole,
                PrecompileText.FromSettings(settings.Ui.Language)).ConfigureAwait(true)
            : await LauncherPrecompile.RunAsync(job, adapter!, settings, installed,
                gamePaths.GameExePath(), token, progress, showConsole).ConfigureAwait(true);
        session.Check();
        string cacheDir = precompileResult.CacheDir;
        string exitText = precompileResult.ExitCode is { } code
            ? code.ToString(CultureInfo.InvariantCulture)
            : "未启动";
        // 退出码写进日志：以前端口自己报错退出 0，我们当成功，界面上什么都不留。
        job.Log($"预编译进程退出码 {exitText}（缓存 {cacheDir}）", "info");
        if (!precompileResult.Ok) return precompileResult;
        session.Check();
        if (!completion.CommitWithMarkers(draft =>
        {
            var publish = LauncherPrecompile.RecordCompletion(precompileResult, draft, installed,
                cacheDir.Length > 0 ? cacheDir : targetCacheDir, stageStartedAt,
                (line, level) => job.Log(line, level), contract);
            session.Check();
            return publish;
        }))
            job.Log("无法保存预编译完成记录", "warn");
        return precompileResult;
    }
}
