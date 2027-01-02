using System.Globalization;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class ShaderPreflight(Func<string, string, RepositoryVersion?> versionFor,
    Func<LauncherSettings, string, string, string, bool> markWarmed)
{
    // A repository preference is not a cache receipt or a statement about support.
    // Recheck the actual installed version: an upgrade may require preparation.
    internal static bool AutoEnabled(LauncherSettings settings, string repo, string version, RepositoryVersion? contract) =>
        settings.Precompile.OnLaunch && (!settings.Precompile.SkipsOnLaunch(repo) ||
            LauncherVersionContract.RequiresPrecompileContract(contract, repo, version));

    internal static bool SupportsLaunchPrecompile(RepositoryVersion? contract, LauncherAdapter? adapter,
        LauncherSettings settings, string repo, string version) =>
        contract is { IsLauncherCompatible: true, ShaderCache: { Supported: true, Precompile: not null } } ||
        (!LauncherDarnerLaunch.PreparesDuringRun(repo, version, contract) && contract?.AllowsAdapterPrecompile != false &&
            contract is not { ShaderCache.Supported: false } && !settings.IsPrecompileUnsupported(repo, version)
            && adapter is not null && LauncherPrecompile.Support(adapter).Supported);

    internal readonly record struct Check(RepositoryVersion? Contract, bool Supported, bool Translated, bool Pending, bool Auto);

    internal Check BeforeExtras(LauncherJob job, LauncherSettings settings, InstalledPort installed,
        LauncherAdapter? adapter, WindowSettings access, LaunchSettingsWrites writes)
    {
        string repo = installed.Repo;
        RepositoryVersion? installedContract = versionFor(repo, installed.Version);
        if (installedContract is { ShaderCache: { Supported: true, Precompile: not null } }
            && settings.IsPrecompileUnsupported(repo, installed.Version))
        {
            if (!writes.SetPrecompileUnsupported(settings, repo, installed.Version, false))
                job.Log("无法保存预编译支持状态", "warn");
        }
        bool canPrecompile = SupportsLaunchPrecompile(installedContract, adapter, settings, repo, installed.Version);
        bool auto = AutoEnabled(settings, repo, installed.Version, installedContract);
        bool shadersTranslated = auto && canPrecompile && ShadersReady(access.Current, repo, installed.Version);
        // 翻译过一次不再翻译，但管线预热是另一件事：它得等端口攒出"已知管线"，所以有补跑窗口。
        bool pipelinesPending = false;
        if (shadersTranslated)
            pipelinesPending = PipelineWarmupPending(job, settings, repo, installed.Version);
        bool needsCompile = auto
            && canPrecompile && (!shadersTranslated || pipelinesPending);

        return new(installedContract, canPrecompile, shadersTranslated, needsCompile, auto);
    }

    internal bool AfterExtras(Check check, LauncherJob job, LauncherSettings settings, InstalledPort installed,
        LaunchSettingsWrites writes)
    {
        string repo = installed.Repo;
        var (installedContract, canPrecompile, shadersTranslated, needsCompile, _) = check;
        if (LauncherDarnerLaunch.PreparesDuringRun(repo, installed.Version, installedContract))
        {
            job.Log("Darner 将在启动时检查并续编着色器和图形管线，进度会显示在启动器中。");
            return false;
        }
        if (installedContract is { ShaderCache.Supported: false })
        {
            needsCompile = false;
            if (!settings.IsPrecompileUnsupported(repo, installed.Version))
            {
                if (!writes.SetPrecompileUnsupported(settings, repo, installed.Version, true))
                    job.Log("无法保存预编译支持状态", "warn");
                job.Log("云端契约声明该版本无需离线预编译，已跳过并直接启动游戏");
            }
        }
        else if (!AutoEnabled(settings, repo, installed.Version, installedContract))
        {
            if (settings.Precompile.SkipsOnLaunch(repo))
                job.Log($"按仓库设置跳过 {repo} 的自动着色器预编译和管线预热");
            return false;
        }
        else if (canPrecompile && !needsCompile && shadersTranslated)
        {
            // extras 若刚合并了新的社区管线种子（drawn-pipelines.txt），索引指纹会变：复查一次是否需要补热。
            needsCompile = PipelineWarmupPending(job, settings, repo, installed.Version);
        }

        return needsCompile;
    }

    /// <summary>缓存目录里编译好的着色器属于哪个版本（空 = 还没编译过）。</summary>
    // 「已翻译」「这个版本契约声明无需预编译」以及「未开版本隔离且本地缓存已有可复用产物」都算就绪，
    // 避免仓库升级后明明本地缓存还在、按钮却误退回「编译着色器」。
    internal bool ShadersReady(LauncherSettings settings, string repo, string version)
    {
        if (settings.IsShaderCompiled(repo, version)) return true;
        // An explicit compile plan supersedes a stale marker even if clearing it failed.
        var contract = versionFor(repo, version);
        if (contract is { ShaderCache.Supported: false } ||
            (contract is not { IsLauncherCompatible: true, ShaderCache.Precompile: not null } &&
             settings.IsPrecompileUnsupported(repo, version)))
            return true;
        return HasReusableLocalCache(settings, repo);
    }

    internal (string Cache, string Pipelines) PrecompileDirectories(LauncherSettings settings, string repo)
    {
        string cache = LauncherPrecompile.PortCacheDir(settings, repo);
        PrecompilePlan? plan = null;
        if (settings.FindInstalled(repo) is { } installed
            && versionFor(repo, installed.Version) is { ShaderCache.Supported: true } version)
        {
            var context = LauncherLaunch.BuildContractContext(installed, settings, version);
            plan = LauncherVersionContract.BuildPrecompilePlan(version, context, out _);
            cache = plan?.CacheDir ?? LauncherVersionContract.ResolveShaderCacheDir(version, context,
                LauncherVersionContract.ResolveSettings(version, context));
        }
        return (cache, LauncherPrecompile.PipelineDirectory(settings, repo, cache, plan));
    }

    internal bool HasReusableLocalCache(LauncherSettings settings, string repo)
    {
        if (LauncherPortRegistry.UsesVersionIsolatedCache(repo, settings.Precompile.CacheMode)) return false;
        var dirs = PrecompileDirectories(settings, repo);
        if (LauncherPortRegistry.IsEngineHook(repo))
            return !LauncherPipelineWarmup.HasShaderIncompleteMarker(dirs.Cache)
                && LauncherEngineHook.HasConvertedAssets(dirs.Cache);
        return LauncherPipelineWarmup.HasReusableCache(dirs.Cache, LauncherPipelineWarmup.IsLarpRepo(repo), dirs.Pipelines);
    }

    internal bool PipelineWarmupPending(LauncherJob job, LauncherSettings settings, string repo, string version)
    {
        bool isLarp = LauncherPipelineWarmup.IsLarpRepo(repo);
        var dirs = PrecompileDirectories(settings, repo);
        bool pipelineInterrupted = LauncherPipelineWarmup.HasPipelineIncompleteMarker(dirs.Cache);
        if (LauncherPortRegistry.IsEngineHook(repo))
        {
            if (pipelineInterrupted)
            {
                job.Log("上次 EngineHook 预编译中途中断，本次接着补完剩余转换与预热");
                return true;
            }
            if (settings.IsPipelineWarm(repo, version, dirs.Pipelines))
                return false;
            return !LauncherEngineHook.HasConvertedAssets(dirs.Cache);
        }
        // 1) 端口的预热台账已经有内容（Darner: warm-done.txt；larp: warm-manifest-v1/v2 / blobs）。
        //    对 larp 而言，如果管线清单（drawn-pipelines.txt / created-pipelines.bin）在本次发生了变化，
        //    仍应继续走第 3 步补热新增管线，而不是被旧的 blobs 永久挡住。
        var index = settings.CurrentPipelineIndex(repo, dirs.Pipelines);
        var recorded = settings.RecordedPipelineIndex(repo, version);
        bool indexChanged = index.Exists && recorded != index;
        // An existing Darner cache can be imported once. Later index changes need fresh work.
        bool import = !isLarp && recorded == LauncherPipelineWarmup.IndexStamp.Unknown;
        if (!pipelineInterrupted && (!indexChanged || import))
        {
            var done = LauncherPipelineWarmup.Output([dirs.Pipelines], null, isLarp);
            if (done.Produced)
            {
                if (!settings.IsPipelineWarm(repo, version, dirs.Pipelines))
                {
                    if (markWarmed(settings, repo, version, dirs.Pipelines))
                        job.Log($"端口已写下 {done.Evidence}（{done.Dir}），记为管线已预热");
                    else
                        job.Log("端口已预热，但无法保存预热记录", "warn");
                }
                return false;
            }
        }

        if (pipelineInterrupted)
        {
            job.Log("上次管线预热中途中断，本次接着补完剩余管线");
            return true;
        }

        // 2) 记过、且那时的索引和现在一模一样 → 这一版的预热仍然算数。
        if (settings.IsPipelineWarm(repo, version, dirs.Pipelines))
            return false;

        // 3) 索引出现了（或又变了）：管线清单是玩出来的（或刚合并社区种子），现在才真的能预热。
        //    不看尝试上限 —— 以前的空跑全发生在「没有索引」的时候，那是环境问题，
        //    不该把额度吃光，更不该让玩家停在「已经预热过」的假象里。
        if (indexChanged)
        {
            string indexName = isLarp
                ? $"{LauncherPipelineWarmup.LarpDrawnPipelinesFile} / {LauncherPipelineWarmup.LarpCreatedPipelinesFile}"
                : LauncherPipelineWarmup.IndexFile;
            job.Log("缓存目录里已有管线索引 "
                    + $"{indexName}（{index.Size.ToString("N0", CultureInfo.InvariantCulture)} 字节）"
                    + "，本次补跑预热");
            return true;
        }

        // 4) 索引没变、也没产出过：按次数封顶，别每次启动都空转一遍几万条着色器。
        int attempts = settings.PipelineWarmAttempts(repo, version);
        if (attempts >= LauncherSettings.PipelineWarmAttemptLimit)
        {
            job.Log("管线预热已达尝试上限，本次跳过；再玩一局、索引变了会再补一次");
            return false;
        }

        job.Log($"着色器已翻译，管线尚未预热（第 {attempts + 1}/{LauncherSettings.PipelineWarmAttemptLimit} 次尝试）");
        return true;
    }

    /// <summary>
    /// 启动前预检缓存目录：建出来并试写一个文件。失败时报完整路径 + 失败在创建还是写入，
    /// 并提示可以改「着色器位置」（issue #39 建议 2 / #43 建议 2）。
    /// </summary>
    internal async Task<LauncherPrecompile.CacheProbeResult?> ProbeAsync(LauncherJob job, LauncherSettings settings,
        string repo, InstalledPort installed, CancellationToken token)
    {
        RepositoryVersion? version = versionFor(repo, installed.Version);
        // Native Darner removed the standalone preload command, but its run
        // command still prepares pipelines under DARNER_CACHE_DIR.
        if (version is not null && !version.ShaderCache.Supported &&
            !LauncherDarnerLaunch.NativeOnly(repo, installed.Version))
        {
            // 这个版本自己声明不用缓存：别为了一个用不到的目录拦住启动。
            job.Log("启动前预检：该版本不使用着色器缓存，跳过缓存目录检查");
            return null;
        }

        string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
        if (cacheDir.Length == 0)
        {
            job.Log("启动前预检：没有解析出缓存目录，跳过缓存目录检查", "warn");
            return null;
        }

        job.Log($"启动前预检：试写缓存目录 {cacheDir}");
        // 探一个可移动盘 / 网络盘上可能很慢，别卡住 UI 线程。
        LauncherPrecompile.CacheProbeResult probe =
            await Task.Run(() => LauncherPrecompile.EnsureCacheWritable(cacheDir), token)
                .WaitAsync(token).ConfigureAwait(false);

        if (probe.Ok)
        {
            job.Log($"启动前预检：缓存目录可写 {probe.Dir}");
            return null;
        }

        job.Log($"启动前预检未通过：着色器缓存{(probe.Step == LauncherPrecompile.CacheProbeStep.Create ? "创建" : "写入")}"
                + $"失败 —— {probe.Dir}：{probe.Error}", "error");
        return probe;
    }
}
