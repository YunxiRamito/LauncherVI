using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using LauncherVI.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _launchCancellation;
    /// <summary>最近一次从目录接口读到的仓库目录，启动/预编译从这里取 version.json 契约。</summary>
    private RepositoryCatalog? _repositoryCatalog;

    /// <summary>始终优先读取进程级共享目录：仓库页刷新目录后启动链路立刻生效，不再被旧字段遮蔽。</summary>
    private RepositoryCatalog? ActiveRepositoryCatalog => LauncherRuntime.RepositoryCatalog ?? _repositoryCatalog;
    private bool _launchInFlight;
    /// <summary>区分不同启动的临时选项和迟到的星探通知。</summary>
    private int _launchFlowGeneration;
    private bool _forceStoppedByUser;
    private Storyboard? _forceStopStoryboard;
    private LauncherJob? _launchJob;
    private bool _launchFailureReported;

    // Late callbacks may only report failures for their own launch.
    private void ReportLaunchJobFailure(LauncherJob job, string stage, string? detail = null,
        Exception? error = null, int? exitCode = null, string? operation = null, RepositoryDownloadTrace? download = null)
    {
        if (!ReferenceEquals(_launchJob, job) || _launchFailureReported || _closed || _forceStoppedByUser ||
            _launchCancellation?.IsCancellationRequested != false || job.State == LauncherJobState.Cancelled)
            return;
        _launchFailureReported = true;
        ReportLaunchFailure(stage, detail, error, exitCode, job.Repo, operation,
            (DateTime.UtcNow - (_launchFlowStartedAt ?? job.StartedAt)).TotalSeconds, download: download);
    }

    private DateTime? _launchFlowStartedAt;
    private bool _minimizedForGame;

    /// <summary>
    /// 瞬时 / 一次性提示（启动中、已取消、缺游戏目录…）：盖住三段状态行。
    /// null 表示显示「构建版本 · 游戏路径 · 预热状态」，见 <see cref="ComposeLaunchStatus"/>。
    /// </summary>
    private string? _launchHintOverride;

    /// <summary>
    /// 这条提示要一直留着（预检拦下启动就是这么用的），别被下一次状态重算冲掉。
    /// 换仓库或再点一次启动时才清。
    /// </summary>
    private bool _launchHintSticky;

    /// <summary>本次会话日志写入自检的结果：false = 日志落不了盘，界面要明说（issue #43 第 5 条）。</summary>
    private bool _launchLogBroken;

    /// <summary>数据根 / 配置 / 部署清单这一组诊断只写一次，别每次刷状态都往日志里灌。</summary>
    private bool _launchDiagnosticsLogged;

    // 端口回执一分多钟才来一行，计时不能靠它驱动：这里用独立秒表每秒刷新一次副标题。
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _stageTimer;
    private DateTime _stageStartedAt;
    private string _stageCaption = string.Empty;
    private int _stageGeneration;

    /// <summary>按钮进度的分段：部署 0–20、校验落地 20–30、着色器 30–95、启动 95–100。</summary>
    private const double DeployBandEnd = 20;
    private const double VerifyBandEnd = 30;
    private const double ShaderBandEnd = 95;

    /// <summary>闪电（MDL2/Fluent 同码位，E945）：这一步包含着色器编译。</summary>
    private const string FlashGlyph = "\uE945";
    private const string DownloadGlyph = "\uE896";
    /// <summary>文件夹（E8B7）：还没选游戏目录时按钮上就是这个图标，点它去选目录。</summary>
    private const string FolderGlyph = "\uE8B7";

    /// <summary>
    /// Point the repository selector at the current catalogue choice and render that
    /// project's icon, name and status on the shell button. The list itself lives in
    /// <see cref="LauncherRepositoryPickerPanel"/>, which draws the archive content.
    /// </summary>
    private void RefreshRepositoryList() => RefreshRepositoryList(deferPanelLoad: false);

    private void RefreshRepositoryList(bool deferPanelLoad, bool useSavedSelection = false)
    {
        _launchHintSticky = false;   // 换了仓库/版本：上一次的预检提示不再适用
        var settings = LauncherRuntime.Settings;
        string? priorId = useSavedSelection ? settings.Ui.SelectedRepo : RepositoryPicker.SelectedRepository;
        if (priorId is null && settings.Ui.SelectedRepo.Length > 0)
            priorId = settings.Ui.SelectedRepo;

        string priorVersion = useSavedSelection ? settings.Ui.SelectedVersion : RepositoryPickerPanel.SelectedVersion;
        if (priorVersion.Length == 0)
            priorVersion = settings.Ui.SelectedVersion;

        if (deferPanelLoad)
            RepositoryPickerPanel.AdoptSelection(priorId ?? string.Empty, priorVersion);
        else
            RepositoryPickerPanel.Load(priorId, priorVersion);
        RenderRepositorySelection();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }

    /// <summary>
    /// 进度的"心跳闸门"：端口的回执不是每秒都变（Darner 的着色器计数 1~2 分钟才跳一次），
    /// 数字一停超过 4 秒就把进度条切成不确定动画，避免看起来像卡死。
    /// </summary>
    private double? GateProgress(string key, double percent)
    {
        lock (_progressGate)
        {
            if (!string.Equals(key, _lastProgressKey, StringComparison.Ordinal))
            {
                _lastProgressKey = key;
                _lastProgressChangeAt = DateTime.UtcNow;
                return percent;
            }
            return (DateTime.UtcNow - _lastProgressChangeAt).TotalSeconds > 4 ? null : percent;
        }
    }

    private readonly object _progressGate = new();
    private string _lastProgressKey = string.Empty;
    private DateTime _lastProgressChangeAt = DateTime.UtcNow;
    private int _larpPipelinePeak;

    /// <summary>
    /// 游戏自己启动阶段的回执（着色器缓存命中数、file x of y）也显示在加载动画上：
    /// 进度压在 95–99 之间，别让人对着一个不动的 95% 干等。
    /// </summary>
    /// <summary>
    /// 端口启动阶段值得给用户看的日志关键点（原样显示，不翻译）：
    /// 图形设备就绪、DLSS 缺文件、预热完成、真正开始进游戏、以及错误行。
    /// </summary>
    private static readonly string[] StartupHighlights =
    [
        "D3D12 device ready",
        "running without DLSS",
        "no NVIDIA files",
        "Shaders preloaded in",
        "Starting the game",
        "error:",
        "cannot",
        "failed",
    ];

    private void ApplyGameStartupLine(string line, int gameGeneration)
    {
        if (line.Length == 0 || _closed || gameGeneration != Volatile.Read(ref _stageGeneration) ||
            (!_launchInFlight && !_inlineLaunchLoading && !_launchLoadingScreenOpen))
            return;

        // Theme screens use the overall 95–99% band. The inline card uses only the
        // displayed stage's measured counts and stays indeterminate for plain log text.
        void Report(string caption, double? overall, double? measured = null) =>
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && gameGeneration == _stageGeneration)
                    SetGameLaunchLoadingStatus(caption, _inlineLaunchLoading ? measured : overall);
            });

        // 先看有没有值得显示的日志关键点：这些比数字更能说明"现在在干什么"。
        foreach (string marker in StartupHighlights)
        {
            if (!line.Contains(marker, StringComparison.OrdinalIgnoreCase))
                continue;
            string caption = line.Length > 90 ? line[..90] + "…" : line;
            double? shownPercent = GateProgress(caption, ShaderBandEnd + 1);
            Report(caption, shownPercent);
            return;
        }

        if (LauncherPrecompileParsing.ParseLarpQueued(line) is { Queued: > 0 } larpQueued)
        {
            int peak = Math.Max(Interlocked.CompareExchange(ref _larpPipelinePeak, 0, 0), larpQueued.Queued);
            Interlocked.Exchange(ref _larpPipelinePeak, peak);
            string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"), 0, peak);
            double? shownLarp = GateProgress($"larp-pipeline 0/{peak}", ShaderBandEnd + 1);
            Report(caption, shownLarp, 0);
            return;
        }

        if (LauncherPrecompileParsing.ParseLarpBeingMade(line) is { } larpRemaining)
        {
            int peak = Math.Max(Interlocked.CompareExchange(ref _larpPipelinePeak, 0, 0), larpRemaining);
            Interlocked.Exchange(ref _larpPipelinePeak, peak);
            if (peak > 0)
            {
                int done = Math.Max(0, peak - larpRemaining);
                double pct = Math.Clamp(done * 100.0 / peak, 0, 100);
                string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"), done, peak);
                double pipelinePercent = ShaderBandEnd + pct * (99 - ShaderBandEnd) / 100;
                double? shownLarp = GateProgress($"larp-pipeline {done}/{peak}", pipelinePercent);
                Report(caption, shownLarp, pct);
                return;
            }
        }

        // 管线预热是游戏自己打的另一支回执（`1,400 of 74,416 pipelines (1 %) about 85 min left`），
        // ParseProgress 认不出来。不在这里单独处理的话，加载界面会一直停在着色器计数上。
        if (LauncherPrecompile.ParsePipelines(line) is { } pipeline)
        {
            string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"),
                pipeline.Done, pipeline.Total);
            if (pipeline.MinutesLeft is { } minutes)
                caption += $"（约剩 {minutes} 分钟）";
            double pipelinePercent = ShaderBandEnd + Math.Clamp(pipeline.Percent, 0, 100) * (99 - ShaderBandEnd) / 100;
            double? shownPipeline = GateProgress($"pipeline {pipeline.Done}/{pipeline.Total}", pipelinePercent);
            Report(caption, shownPipeline, LaunchProgressPresentation.StagePercent(pipeline.Done, pipeline.Total));
            return;
        }

        var parsed = LauncherPrecompile.ParseProgress(line);
        var counts = LauncherPrecompile.ParseCounts(line);
        if (parsed is null && counts is null)
            return;

        double percent = parsed is { } progress
            ? ShaderBandEnd + Math.Clamp(progress.Percent, 0, 100) * (99 - ShaderBandEnd) / 100
            : ShaderBandEnd + 1;
        string text = counts is { Total: > 0 } counter
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), counter.Current, counter.Total)
            : _text.Get("launchStarting");
        double? shown = GateProgress(counts is { } gate ? $"{gate.Current}/{gate.Total}" : text, percent);
        Report(text, shown, counts is { } c ? LaunchProgressPresentation.StagePercent(c.Current, c.Total) : null);
    }

    // Capture ownership while the parent is still alive. Nerr can leave immediately
    // after showing the game window, before the next poll completes.
    private static Task<Process?> ObserveNerrGameAsync(Process wrapper, string root, CancellationToken token) =>
        Task.Run<Process?>(async () =>
        {
            Process? pending = null;
            try
            {
                int pid = wrapper.Id;
                long start = wrapper.StartTime.ToUniversalTime().Ticks;
                // First-run preparation can be lengthy. A launcher left idle on its
                // own error screen must not keep our loading overlay open forever.
                var elapsed = Stopwatch.StartNew();
                while (elapsed.Elapsed < TimeSpan.FromMinutes(30))
                {
                    token.ThrowIfCancellationRequested();
                    if (pending is not null)
                    {
                        pending.Refresh();
                        if (pending.HasExited)
                        {
                            pending.Dispose();
                            pending = null;
                        }
                        else if (pending.MainWindowHandle != IntPtr.Zero)
                        {
                            var game = pending;
                            pending = null;
                            return game;
                        }
                    }
                    if (wrapper.HasExited)
                        return null;
                    if (pending is null)
                    {
                        foreach (var child in Process.GetProcessesByName("larp"))
                        {
                            try
                            {
                                if (pending is not null || child.HasExited)
                                    continue;
                                bool owned = ProcessOwnershipProbe.Probe(pid, start, child.Id) == ForegroundOwnership.OwnedChild;
                                if (LauncherNerrNative.IsGameImage(root, owned ? child.MainModule?.FileName : null, owned))
                                    pending = child;
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                            {
                                // The temporary compiler may already have exited.
                            }
                            finally { if (!ReferenceEquals(child, pending)) child.Dispose(); }
                        }
                    }
                    await Task.Delay(350, token).ConfigureAwait(false);
                }
                return null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
            finally { pending?.Dispose(); }
        }, token);

    /// <summary>等游戏窗口出现（最久 120 秒）；进程先退出就直接返回，交给退出监控处理。</summary>
    private static Task<StartupWindowObservation> ObserveStartupWindowAsync(Process process, CancellationToken token) =>
        Task.Run(async () =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (process.HasExited)
                        return StartupWindowObservation.ExitedBeforeWindow;
                    process.Refresh();
                    if (process.MainWindowHandle != IntPtr.Zero)
                        return StartupWindowObservation.Seen;
                    await Task.Delay(250, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return StartupWindowObservation.Unknown;
                }
                catch (InvalidOperationException)
                {
                    return StartupWindowObservation.Unknown;
                }
            }
            return StartupWindowObservation.Unknown;
        });

    /// <summary>
    /// 目录刷新后记住的版本已经不存在、被面板清掉时重算按钮与副标题：
    /// 否则副标题还写着旧版本，按钮永远停在「更新仓库」。
    /// </summary>
    private void RefreshSelectionAfterCatalog()
    {
        RenderRepositorySelection();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
        PersistSelectedRepository();
    }

    private void RenderRepositorySelection()
    {
        string repo = RepositoryPickerPanel.SelectedRepo;
        string placeholder = _text.Get("repository");
        if (repo.Length == 0)
            RepositoryPicker.ShowSelection(null, string.Empty, string.Empty, string.Empty, placeholder);
        else if (repo == CustomRepositoryId)
        {
            string file = Path.GetFileName(LauncherRuntime.Settings.Ui.CustomRepositoryExecutable);
            RepositoryPicker.ShowSelection(repo, _text.Get("customRepository"), file, string.Empty, placeholder,
                OnLaunchPage ? null : file);
        }
        else
        {
            string name = RepositoryColors.Label(repo);
            string title = OnLaunchPage ? _text.Get("shellAllVersions") : name;
            string detail = DescribeRepositoryDetail(repo);
            if (OnLaunchPage) detail = $"{name}  ·  {detail}";
            // A published build may not exist in the separate dashboard snapshot.
            string iconPath = LauncherIcons.Resolve(repo);
            // The home wordmark already identifies the port. Retain the full localized
            // build description for the icon tooltip, screen readers and the launch shelf.
            string version = RepositoryPickerPanel.SelectedVersion;
            if (version.Length == 0)
                version = LauncherRuntime.InstalledFor(repo)?.Version ?? detail;
            RepositoryPicker.ShowSelection(repo, title, detail, iconPath, placeholder, OnLaunchPage ? null : version);
            if (iconPath.Length == 0 && ActiveRepositoryCatalog?.Find(repo) is { } record)
                _selectedIconLoad = LoadSelectedIconAsync(repo, record.Icon);
        }

        // 当前选中的仓库有没有更新的构建：角标跟着选中项走，不看别的仓库。
        string? latest = LauncherRuntime.Settings.Updates.LastResult?.Updates
            .FirstOrDefault(candidate => string.Equals(candidate.Repo, repo, StringComparison.OrdinalIgnoreCase))
            ?.LatestVersion;
        bool newer = latest is { Length: > 0 }
            && LauncherRuntime.Settings.FindInstalled(repo) is { } installed
            && !string.Equals(installed.Version, latest, StringComparison.OrdinalIgnoreCase);
        RepositoryPicker.SetUpdateAvailable(newer);
        ShowHomeRepository(repo, placeholder);
        RefreshSelectedFps();
    }

    /// <summary>
    /// 按钮副标题：选过构建日期就显示「2026-12-03 第1次构建」，
    /// 没有构建日期时退回仓库自己的状态文案。
    /// </summary>
    private string DescribeRepositoryDetail(string repo)
    {
        string version = RepositoryPickerPanel.SelectedVersion;
        return version.Length > 0
            ? LauncherRepositoryPickerPanel.DescribeVersion(_text, version, string.Empty)
            : DescribeRepositoryStatus(repo);
    }

    private string DescribeRepositoryStatus(string repo)
    {
        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is not null)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowInstalled"), installed.Version);

        var project = LauncherRuntime.Catalog.Find(repo);
        if (project is { Deployable: true })
            return project.Stars > 0
                ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowAvailable"), project.Stars)
                : _text.Get("repositoryRowAvailableNoStars");
        return _text.Get("repositoryRowUnavailable");
    }

    private string? SelectedRepository => RepositoryPicker.SelectedRepository;

    /// <summary>缓存目录里编译好的着色器属于哪个版本（空 = 还没编译过）。</summary>
    // 「已翻译」「这个版本契约声明无需预编译」以及「未开版本隔离且本地缓存已有可复用产物」都算就绪，
    // 避免仓库升级后明明本地缓存还在、按钮却误退回「编译着色器」。
    private bool ShadersReady(string repo, string version)
    {
        var settings = LauncherRuntime.Settings;
        if (settings.ShadersUsable(repo, version))
            return true;
        if (VersionFor(repo, version) is { ShaderCache.Supported: false })
            return true;
        if (settings.Precompile.CacheMode != "perPort" && HasReusableLocalCache(settings, repo))
            return true;
        return false;
    }

    private (string Cache, string Pipelines) PrecompileDirectories(LauncherSettings settings, string repo)
    {
        string cache = LauncherPrecompile.PortCacheDir(settings, repo);
        PrecompilePlan? plan = null;
        if (settings.FindInstalled(repo) is { } installed
            && VersionFor(repo, installed.Version) is { ShaderCache.Supported: true } version)
        {
            var context = BuildContractContext(installed, version);
            plan = LauncherVersionContract.BuildPrecompilePlan(version, context, out _);
            cache = plan?.CacheDir ?? LauncherVersionContract.ResolveShaderCacheDir(version, context,
                LauncherVersionContract.ResolveSettings(version, context));
        }
        return (cache, LauncherPrecompile.PipelineDirectory(settings, repo, cache, plan));
    }

    private bool HasReusableLocalCache(LauncherSettings settings, string repo)
    {
        var dirs = PrecompileDirectories(settings, repo);
        return LauncherPipelineWarmup.HasReusableCache(dirs.Cache, LauncherPipelineWarmup.IsLarpRepo(repo), dirs.Pipelines);
    }

    private bool PipelineWarmupPending(LauncherJob job, LauncherSettings settings, string repo, string version)
    {
        bool isLarp = LauncherPipelineWarmup.IsLarpRepo(repo);
        var dirs = PrecompileDirectories(settings, repo);
        bool pipelineInterrupted = LauncherPipelineWarmup.HasPipelineIncompleteMarker(dirs.Cache);
        // 1) 端口的预热台账已经有内容（Darner: warm-done.txt；larp: warm-manifest-v1/v2 / blobs）。
        //    对 larp 而言，如果管线清单（drawn-pipelines.txt / created-pipelines.bin）在本次发生了变化，
        //    仍应继续走第 3 步补热新增管线，而不是被旧的 blobs 永久挡住。
        var index = settings.CurrentPipelineIndex(repo, dirs.Pipelines);
        bool indexChanged = index.Exists && settings.RecordedPipelineIndex(repo, version) != index;
        if (!pipelineInterrupted && (!isLarp || !indexChanged))
        {
            var done = LauncherPipelineWarmup.Output([dirs.Pipelines], null, isLarp);
            if (done.Produced)
            {
                if (!settings.IsPipelineWarm(repo, version, dirs.Pipelines))
                {
                    settings.MarkPipelineWarmed(repo, version, dirs.Pipelines);
                    LauncherRuntime.Save();
                    job.Log($"端口已写下 {done.Evidence}（{done.Dir}），记为管线已预热");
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

    // ---------------------------------------------------------------- 启动前预检（issue #39 / #43）

    /// <summary>
    /// 这条启动链路真的要外部游戏路径吗：看契约（version.json）里有没有引用
    /// <c>{gameExe}</c> / <c>{gameDir}</c>，没有契约才回落到适配清单的参数模板。
    /// 不需要外部游戏的端口不受预检影响 —— 那是「不该被要求配游戏目录」的那一半。
    /// </summary>
    private bool LaunchNeedsGamePath(string repo, string version, LauncherAdapter? adapter) =>
        ContractNeedsGamePath(repo, version, adapter) ?? false;

    /// <summary>
    /// 契约 / 适配清单说这个端口要不要游戏路径。<c>null</c> = 两边都查不到（目录还没拉到、
    /// 也不是适配清单里的仓库），此时无法判断 —— 状态行按"可能就是缺游戏目录"提示，
    /// 但启动预检不会拿它去拦人。
    /// </summary>
    private bool? ContractNeedsGamePath(string repo, string version, LauncherAdapter? adapter)
    {
        if (version.Length > 0 && ActiveRepositoryCatalog?.Find(repo) is { } project)
        {
            RepositoryVersion? contract = project.Versions.FirstOrDefault(item =>
                string.Equals(item.Name, version, StringComparison.OrdinalIgnoreCase));
            if (contract is not null)
                return LauncherVersionContract.NeedsGamePath(contract);
        }
        if (adapter is not null)
            return AdapterNeedsGamePath(adapter);
        return null;
    }

    /// <summary>适配清单里的参数模板 / 环境变量有没有引用游戏路径（契约缺失时的兜底）。</summary>
    private static bool AdapterNeedsGamePath(LauncherAdapter? adapter)
    {
        if (adapter is null)
            return false;

        if (adapter.Launch is { } launch)
        {
            if (TemplateNeedsGamePath(launch.ArgsTemplate) || TemplateNeedsGamePath(launch.AlwaysArgs))
                return true;
            if (launch.Env.Values.Any(LauncherVersionContract.ReferencesGamePlaceholder))
                return true;
        }

        if (adapter.Preload is { } preload)
        {
            if (TemplateNeedsGamePath(preload.ArgsTemplate))
                return true;
            if (preload.Env.Values.Any(LauncherVersionContract.ReferencesGamePlaceholder))
                return true;
        }

        return false;
    }

    private static bool TemplateNeedsGamePath(IEnumerable<LaunchTemplateItem> items)
    {
        foreach (LaunchTemplateItem item in items)
        {
            if (LauncherVersionContract.ReferencesGamePlaceholder(item.Literal)
                || LauncherVersionContract.ReferencesGamePlaceholder(item.Value))
                return true;
            if (item.Args is { } nested && TemplateNeedsGamePath(nested))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 启动前预检游戏路径。缺失时只在界面上提示去「设置 → 游戏目录」并返回 false ——
    /// 调用方据此直接结束这次启动，端口进程一个都不拉。
    /// <para>
    /// 游戏程序在、归档不在时走另一条收尾：归档是端口启动的硬条件（缺一个就 exit 1），
    /// 而「游戏目录选到了包的外层」这件事只有启动器这边能说清楚，所以直接弹窗，
    /// 不再让用户等一轮预编译 / 预热之后只拿到一句「代码 1」。
    /// </para>
    /// </summary>
    private async Task<bool> PreflightGamePathAsync(LauncherJob job, string repo, LauncherAdapter? adapter,
        string wanted)
    {
        var settings = LauncherRuntime.Settings;
        string version = wanted.Length > 0
            ? wanted
            : LauncherRuntime.InstalledFor(repo)?.Version ?? string.Empty;

        if (!LaunchNeedsGamePath(repo, version, adapter))
        {
            // 契约里没有 {gameExe}/{gameDir}：这个端口不需要外部游戏，不拿游戏目录去拦它。
            job.Log("启动前预检：契约没有引用游戏路径，跳过游戏目录检查");
            return true;
        }

        if (!ArchiveCheckDisabled(settings.Params))
            await ResolveNestedGameDirectoryAsync(job).ConfigureAwait(true);
        if (LauncherRuntime.GameReady())
        {
            if (await DescribeArchiveProblemAsync(job).ConfigureAwait(true) is { } problem)
            {
                string archiveError = problem.Message;
                // 端口还没拉起来：任务标记失败 + 应用内错误框，和缓存预检失败同一条收尾。
                ReportLaunchJobFailure(job, "launch-archives", operation: problem.Operation);
                job.Finish(LauncherJobState.Failed, null, archiveError);
                await FailAsync(_text.Get("launchGameArchivesTitle"), archiveError).ConfigureAwait(true);
                return false;
            }
            job.Log($"启动前预检：游戏目录就绪 {settings.GameDir}");
            return true;
        }

        bool empty = string.IsNullOrWhiteSpace(settings.GameDir);
        string detail = empty
            ? "未设置游戏目录"
            : $"游戏目录里找不到游戏程序（gameDir={settings.GameDir}，gameExe={(settings.GameExe.Length > 0 ? settings.GameExe : LauncherScan.GameExeName)}）";
        job.Log($"启动前预检未通过：{detail}；这份契约的启动参数引用了游戏路径，"
                + "端口没有它就会在自己的目录里找游戏然后退出。请到「设置 → 游戏目录」里指定。", "error");
        // 留在这里直到用户处理：状态行本身也会写「游戏目录未设置（设置 → 游戏目录）」，
        // 这条只是把"你刚点的这一下为什么没动"当场说清楚。
        ReportLaunchJobFailure(job, "launch-game-dir", detail, operation: empty ? "Missing" : "Invalid");
        SetLaunchHintSticky(_text.Get(empty ? "launchGameDirMissingHint" : "launchGameDirInvalidHint"));
        return false;
    }

    /// <summary>
    /// 归档预检：游戏程序在、<c>.rpf</c> 不在旁边时返回要说给用户的话；能继续启动时返回 null。
    /// <para>
    /// 端口（Darner / VIctory）只在游戏 exe 旁边找归档，缺一个就自己 exit 1，
    /// 用户看到的是「游戏异常退出（代码 1）」。这里把同一件事提前判掉，并指出
    /// 整套归档其实在哪一层 —— 常见原因是解压时多套了一个文件夹。
    /// </para>
    /// <para>
    /// 用户在启动参数里显式关掉端口的归档检查（<c>--set DARNER_ARCHIVE_CHECK=0</c>）
    /// 时不拦：那是给知道自己目录结构的用户留的口子，端口本身也认这个开关。
    /// </para>
    /// </summary>
    private async Task<(string Operation, string Message)?> DescribeArchiveProblemAsync(LauncherJob job)
    {
        var settings = LauncherRuntime.Settings;
        string gameExe = LauncherRuntime.GameExePath();
        if (gameExe.Length == 0)
            return null;

        if (ArchiveCheckDisabled(settings.Params))
        {
            job.Log("启动前预检：已用 --set DARNER_ARCHIVE_CHECK=0 关掉端口归档检查，跳过归档预检");
            return null;
        }

        LauncherGameAssets.ArchiveCheck check;
        try
        {
            // 子目录探测是真的读盘（多套两层时最坏要列几百个目录），别占 UI 线程。
            check = await Task.Run(() => LauncherGameAssets.Inspect(gameExe)).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            job.Log($"启动前预检：归档检查读盘失败（{error.GetType().Name} {error.Message}），跳过", "warn");
            return null;
        }

        string gameDir = Path.GetDirectoryName(gameExe) ?? settings.GameDir;
        if (check.Ok)
        {
            if (string.Equals(Path.GetFileName(gameExe), LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase)
                && LauncherGameAssets.MissingArchives(gameDir).Count < LauncherGameAssets.Archives.Length)
            {
                var missingDlls = LauncherGameAssets.MissingTitleDlls(gameDir);
                if (missingDlls.Count > 0)
                {
                    job.Log($"启动前预检警告：{gameDir} 缺少 {missingDlls.Count} 个随附标题 DLL（{string.Join("、", missingDlls)}），" +
                            "运行时可能报 missing binding 并在初始化阶段崩溃", "warn");
                }
            }
            return null;
        }

        // 标题的导入表引用这 4 个随附 DLL 的导出。缺了 larp 会在绑定阶段打印
        // 「0 title, N missing」，随后在系统初始化阶段触发 0x80000003；
        // 归档的问题一并说清楚，用户才知道这一份目录到底缺什么。
        var absentDlls = LauncherGameAssets.MissingTitleDlls(gameDir);
        string dllNote = absentDlls.Count == 0
            ? string.Empty
            : "\n" + string.Format(CultureInfo.CurrentCulture, _text.Get("launchGameTitleDllsMissingFormat"),
                absentDlls.Count, string.Join("、", absentDlls), gameDir);
        if (absentDlls.Count > 0)
            job.Log($"启动前预检未通过：{gameDir} 还缺 {absentDlls.Count} 个随附标题 DLL（{string.Join("、", absentDlls)}）", "error");

        if (check.ArchiveDir.Length > 0)
        {
            job.Log($"启动前预检未通过：{gameDir} 里没有归档，整套 .rpf 在 {check.ArchiveDir}", "error");
            return ("ArchivesNested", string.Format(CultureInfo.CurrentCulture, _text.Get("launchGameArchivesNestedFormat"),
                check.ArchiveDir, gameDir) + dllNote);
        }

        if (check.Missing.Count == LauncherGameAssets.Archives.Length)
        {
            job.Log($"启动前预检未通过：{gameDir} 里一个游戏归档都没有", "error");
            return ("ArchivesEmpty", string.Format(CultureInfo.CurrentCulture, _text.Get("launchGameArchivesEmptyFormat"), gameDir) + dllNote);
        }

        string list = string.Join("、", check.Missing);
        job.Log($"启动前预检未通过：{gameDir} 缺 {check.Missing.Count} 个归档 —— {list}", "error");
        return ("ArchivesPartial", string.Format(CultureInfo.CurrentCulture, _text.Get("launchGameArchivesPartialFormat"),
            check.Missing.Count, list, gameDir) + dllNote);
    }

    /// <summary>用户在启动参数里关掉了端口的归档检查吗（<c>DARNER_ARCHIVE_CHECK=0</c>）。</summary>
    private static bool ArchiveCheckDisabled(LaunchParamsSettings parameters)
    {
        foreach (var entry in LauncherLaunch.EnabledSets(parameters.ExtraSets))
        {
            if (string.Equals(entry.Name, "DARNER_ARCHIVE_CHECK", StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Value.Trim(), "0", StringComparison.Ordinal))
                return true;
        }
        foreach (string argument in parameters.ExtraArgs)
        {
            if (string.Equals(argument.Trim(), "DARNER_ARCHIVE_CHECK=0", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 启动前预检缓存目录：建出来并试写一个文件。失败时报完整路径 + 失败在创建还是写入，
    /// 并提示可以改「着色器位置」（issue #39 建议 2 / #43 建议 2）。
    /// </summary>
    private async Task<bool> PreflightCacheDirAsync(LauncherJob job, string repo, InstalledPort installed)
    {
        var settings = LauncherRuntime.Settings;
        RepositoryVersion? version = VersionFor(repo, installed.Version);
        if (version is not null && !version.ShaderCache.Supported)
        {
            // 这个版本自己声明不用缓存：别为了一个用不到的目录拦住启动。
            job.Log("启动前预检：该版本不使用着色器缓存，跳过缓存目录检查");
            return true;
        }

        string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
        if (cacheDir.Length == 0)
        {
            job.Log("启动前预检：没有解析出缓存目录，跳过缓存目录检查", "warn");
            return true;
        }

        job.Log($"启动前预检：试写缓存目录 {cacheDir}");
        // 探一个可移动盘 / 网络盘上可能很慢，别卡住 UI 线程。
        LauncherPrecompile.CacheProbeResult probe =
            await Task.Run(() => LauncherPrecompile.EnsureCacheWritable(cacheDir), CancellationToken.None)
                .ConfigureAwait(true);

        if (probe.Ok)
        {
            job.Log($"启动前预检：缓存目录可写 {probe.Dir}");
            return true;
        }

        string step = _text.Get(probe.Step == LauncherPrecompile.CacheProbeStep.Create
            ? "launchCacheStepCreate"
            : "launchCacheStepWrite");
        string detail = string.Format(CultureInfo.CurrentCulture, _text.Get("launchCacheFailedFormat"),
            probe.Dir, step, probe.Error);
        // 能怎么办：说清可以改「着色器位置」，别让人以为只能去提权（issue #39 建议 2 / #43 建议 2）。
        detail += "\n" + _text.Get("launchCacheHint");
        // 只有真的低完整性 / 日志写不进去时才多这一句；正常环境下弹窗里就是那几行。
        string context = DescribePermissionContext();
        if (context.Length > 0)
            detail += "\n" + context;

        job.Log($"启动前预检未通过：着色器缓存{(probe.Step == LauncherPrecompile.CacheProbeStep.Create ? "创建" : "写入")}"
                + $"失败 —— {probe.Dir}：{probe.Error}", "error");
        ReportLaunchJobFailure(job, "launch-cache", probe.Error, operation: probe.Step.ToString());
        job.Finish(LauncherJobState.Failed, null, detail);
        await FailAsync(_text.Get("launchCacheFailedTitle"), detail).ConfigureAwait(true);
        return false;
    }

    /// <summary>
    /// 权限类失败的额外一句：低完整性 / 日志写不进去时，光说 Access is denied 谁也猜不到原因。
    /// 正常 Medium/High 且日志正常时返回空串（界面不出现任何额外提示）。
    /// </summary>
    private string DescribePermissionContext()
    {
        var lines = new List<string>();
        if (LauncherIntegrity.IsLow)
            lines.Add(_text.Get("launchLowIntegrityHint"));
        if (_launchLogBroken || LauncherLog.WriteBroken)
            lines.Add(string.Format(CultureInfo.CurrentCulture, _text.Get("launchLogUnavailableFormat"),
                LauncherLog.LogFilePath));
        return string.Join("\n", lines);
    }

    // ---------------------------------------------------------------- 状态行与诊断（三段分开）

    /// <summary>主界面副标题：构建版本 / 游戏路径 / 预热状态三段各自取值，谁都不替谁下结论。</summary>
    private string ComposeLaunchStatus()
    {
        EnsureLaunchDiagnostics();
        // 别的面板可能已经刷新过仓库目录：同步过来，状态行与后续启动始终对齐最新契约。
        _repositoryCatalog = ActiveRepositoryCatalog;

        // 低完整性有独立的可操作提醒，日志写入问题仍保留原来的诊断提示。
        var warnings = new List<string>();
        if (_launchLogBroken || LauncherLog.WriteBroken)
            warnings.Add(_text.Get("launchStatusLogBroken"));

        // With no selection the CTA already tells the player which step is
        // next. It may still be the game directory, before choosing a project.
        if (SelectedRepository is { Length: > 0 } repo &&
            ComposeRepositoryStatus(repo) is { Length: > 0 } status)
            warnings.Add(status);
        return string.Join("\n", warnings);
    }

    /// <summary>
    /// 启动按钮的副标题。**非必要不显示**：正常情况下返回空串，按钮下面干干净净。
    /// 只有三类内容值得占这行位置：
    /// <list type="bullet">
    /// <item>拦得住启动的问题（没配游戏目录）</item>
    /// <item>用户主动关掉了启动预热（会影响体验，得让他知道）</item>
    /// <item>正在跑任务时的进度/提示 —— 那条走 <see cref="RenderLaunchHint"/> 的 hint 参数，不在这里</item>
    /// </list>
    /// 构建版本号以前一直挂着，但它随时可在「关于」和仓库面板看到，属于"不必要"。
    /// </summary>
    private string ComposeRepositoryStatus(string repo)
    {
        var settings = LauncherRuntime.Settings;
        var installed = LauncherRuntime.InstalledFor(repo);

        // 没部署：按钮本身就是「部署仓库」，不需要再解释一句。
        if (installed is null)
            return string.Empty;

        var notes = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.GameDir))
            notes.Add(_text.Get("launchStatusGameDirMissing"));
        if (!settings.Precompile.OnLaunch)
            notes.Add(_text.Get("launchStatusWarmDisabled"));

        return string.Join(" · ", notes);
    }

    /// <summary>
    /// 预热状态。原先拼在三段状态里，现在只在「启动预热被关掉」时用得上。
    /// 判定顺序：没部署 → 已就绪 → 启动预热已关 → 缺游戏目录被跳过 → 还没预热。
    /// </summary>
    private string DescribeShaderStatus(string repo, InstalledPort? installed)
    {
        if (installed is null)
            return _text.Get("launchStatusWarmNotDeployed");

        var settings = LauncherRuntime.Settings;
        if (ShadersReady(repo, installed.Version))
            return _text.Get("launchShadersReady");
        if (!settings.Precompile.OnLaunch)
            return _text.Get("launchStatusWarmDisabled");
        // 契约查得到就说实话（不需要游戏路径的端口不受影响），查不到时按"可能就是缺游戏目录"提示：
        // 宁可少说一句「已就绪」，也不能把一句没兑现的完成状态给用户。
        bool? needsGame = ContractNeedsGamePath(repo, installed.Version, LauncherRuntime.AdapterFor(repo));
        if (!LauncherRuntime.GameReady() && needsGame != false)
            return _text.Get("launchStatusWarmSkippedNoGame");
        return _text.Get("launchStatusWarmPending");
    }

    private async void MoveGuideButton_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || Root.XamlRoot is not { } root) return;
        OnlineStatusFlyout.Hide();
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string userFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Keep both paths selectable if a low-integrity process cannot open Explorer.
        string body = $"{_text.Get("homeMoveGuideSteps")}\n\n{AppContext.BaseDirectory}";
        if (!string.IsNullOrEmpty(userFolder))
            body += $"\n→ {userFolder}";
        var dialog = LauncherDialog.Create(root, theme, _text.Get("homeMoveGuide"),
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: _text.Get("repoManageOpenFolder"),
            secondaryButtonText: string.IsNullOrEmpty(userFolder) ? null : _text.Get("homeOpenUserFolder"),
            closeButtonText: _text.Get("close"), defaultButton: ContentDialogButton.Close);
        var result = await LauncherDialog.ShowSerializedAsync(dialog, "ui");
        if (_closed) return;
        if (result == ContentDialogResult.Primary)
            LauncherPaths.RevealInExplorer(AppContext.BaseDirectory);
        else if (result == ContentDialogResult.Secondary)
            LauncherPaths.RevealInExplorer(userFolder);
    }

    /// <summary>把状态行写进按钮副标题；<paramref name="hint"/> 为 null 时用三段状态。</summary>
    private void RenderLaunchHint(string? hint)
    {
        string text = hint ?? string.Empty;
        if (LaunchHint.Text != text)
            LaunchHint.Text = text;
        LaunchHint.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        // 按钮内容里的 TextBlock 在 UIA 树上不一定单独可读：同一句话挂到按钮的 HelpText 上，
        // 屏幕阅读器与 UI 自动化都能取到（排查问题时也靠它取证）。
        AutomationProperties.SetHelpText(LaunchButton, text);
        // The single-line hint can be trimmed in compact layouts.
        string diagnostics = DescribeDiagnostics();
        ToolTipService.SetToolTip(LaunchButton, string.IsNullOrWhiteSpace(text) ? diagnostics : $"{text}\n\n{diagnostics}");
    }

    /// <summary>
    /// 诊断信息（issue #39 建议 4 / #43 建议 6）：当前进程实际用着哪一套目录。
    /// 用户很容易把另一套数据目录里的版本当成「当前状态」，所以这三行必须在状态与日志里都出现。
    /// </summary>
    private static string DescribeDiagnostics() =>
        $"数据根目录：{LauncherPaths.DataDir}\n"
        + $"配置文件：{LauncherPaths.SettingsFile}\n"
        + $"部署清单：{LauncherInstalledBuilds.StoreFile}";

    /// <summary>本次会话第一次算状态时做一次：日志写入自检 + 把诊断与完整性级别写进日志。</summary>
    private void EnsureLaunchDiagnostics()
    {
        if (_launchDiagnosticsLogged)
            return;
        _launchDiagnosticsLogged = true;

        // 先自检：日志写不进去时，后面所有"失败要落盘"的话都无从谈起，界面必须知道这件事。
        _launchLogBroken = !LauncherLog.VerifyWritable("启动器启动");
        LauncherLog.Write("launch", $"{DescribeDiagnostics().Replace("\n", "；")}；{LauncherIntegrity.Describe()}");
        if (_launchLogBroken)
        {
            // 这条写不进日志也不奇怪 —— 所以它同时会在状态行里出现（ComposeLaunchStatus）。
            LauncherLog.Write("launch", $"日志写入失败：{LauncherLog.LastWriteFailure}");
        }
    }

    /// <summary>每次启动都把这套诊断写进任务日志：拉起端口之后回头翻，能确认是哪一套目录在跑。</summary>
    private void LogLaunchDiagnostics(LauncherJob job, string repo, string wanted)
    {
        EnsureLaunchDiagnostics();
        foreach (string line in DescribeDiagnostics().Split('\n'))
            job.Log(line);
        job.Log($"完整性：{LauncherIntegrity.Describe()}");
        if (LauncherRuntime.Settings.GameDir.Length == 0)
            job.Log("游戏目录：未设置（「设置 → 游戏目录」）", "warn");
        else
            job.Log($"游戏目录：{LauncherRuntime.Settings.GameDir}（游戏程序：{LauncherRuntime.GameExePath()}）");
        job.Log($"选中仓库：{repo}（版本 {wanted}）");
        if (_launchLogBroken || LauncherLog.WriteBroken)
            job.Log($"日志写入失败：{LauncherLog.LastWriteFailure}（本次诊断可能只剩界面上的这几行）", "error");
    }

    private async Task CleanMemoryBeforeGameAsync(CancellationToken token, string? nextStageText = null)
    {
        token.ThrowIfCancellationRequested();
        bool enabled = LauncherRuntime.Settings.Launch.CleanMemoryBeforeGame;
        bool started = false;
        var result = await LauncherMemoryCleanup.BeforeGameAsync(enabled, token, onStarting: () =>
        {
            started = true;
            if (_inlineLaunchLoading || _launchLoadingScreenOpen)
                StartStage(_text.Get("memoryCleanupStage"));
        });
        token.ThrowIfCancellationRequested();
        if (!started) return;
        LauncherLog.Write("launch", $"System memory cleanup (working sets + standby list): {result}");
        if (_inlineLaunchLoading || _launchLoadingScreenOpen)
            StartStage(nextStageText ?? _text.Get("launchStarting"));
    }

    private bool CheckLowMemoryHeadroom(LauncherJob job, string stageLabel)
    {
        var sample = LauncherMemoryCleanup.ReadMemoryHeadroom();
        var level = LauncherMemoryCleanup.EvaluateMemoryHeadroom(sample);
        if (level == MemoryHeadroomLevel.Healthy || sample is not { } mem)
            return false;
        string availPhys = LauncherMemoryCleanup.FormatGiB(mem.AvailablePhysicalBytes);
        string availCommit = LauncherMemoryCleanup.FormatGiB(mem.AvailablePageFileBytes);
        string totalPhys = LauncherMemoryCleanup.FormatGiB(mem.TotalPhysicalBytes);
        string formatKey = level == MemoryHeadroomLevel.Critical
            ? "memoryLowCriticalFormat"
            : "memoryLowWarningFormat";
        string detail = string.Format(CultureInfo.CurrentCulture, _text.Get(formatKey), availPhys, availCommit);
        job.Log($"[{stageLabel}] {detail}（总物理内存 {totalPhys} GiB）", "warn");
        LauncherLog.Write("launch",
            $"Low memory headroom ({level}) before {stageLabel}: availPhys={availPhys} GiB, availCommit={availCommit} GiB, totalPhys={totalPhys} GiB");
        ShowLauncherNotice("memory.low", _text.Get("memoryLowNoticeTitle"), detail);
        return true;
    }

    /// <summary>
    /// 默认只部署选中的版本和组件。开启一键启动后，部署成功会继续预检、编译和启动。
    /// </summary>
    private async Task RunLaunchFlowAsync(bool fromButton = false, LaunchTrial? trial = null)
    {
        if (_closed || _updateHandoffInProgress || _closingForExplicitUpdate || _exitRequested || RequiredUpdateBlocking ||
            SkinEditorOpen || _launchInFlight || _waitingForNoticePolicy)
            return;
        if (_clearingShaders)
        {
            SetLaunchHint(_text.Get("precompileClearing"));
            return;
        }
        // Preserve the clicked repository and version across the first online policy check.
        var pendingRepository = SelectedRepository;
        var pendingVersion = RepositoryPickerPanel.SelectedVersion;
        if (pendingRepository is { Length: > 0 } && !await LaunchAllowedByNoticesAsync()) return;
        if (_closed || _exitRequested || _closingForExplicitUpdate || _updateHandoffInProgress || _launchInFlight ||
            SkinEditorOpen || RequiredUpdateBlocking || _clearingShaders || pendingRepository != SelectedRepository ||
            pendingVersion != RepositoryPickerPanel.SelectedVersion) return;
        using var operation = LauncherRuntime.PortOperation.TryEnter();
        if (operation is null)
        {
            if (!_launchInFlight)
                SetLaunchHint(_text.Get("shaderCleanupBusy"));
            return;
        }
        if (SelectedRepository is not { Length: > 0 } repo)
        {
            OpenRepositoryPicker();
            return;
        }
        // A later catalog refresh must not silently change the version after this point.
        string requestedVersion = pendingVersion;
        if (trial is not null)
        {
            if (!trial.Matches(LauncherRuntime.InstalledFor(repo)) ||
                (requestedVersion.Length > 0 && !LauncherRepositoryInstall.Same(requestedVersion, trial.Version)))
            {
                SetLaunchHintSticky(_text.Get("recoverySelectionChanged"));
                return;
            }
            requestedVersion = trial.Version;
        }

        var settings = LauncherRuntime.Settings;
        // 适配器只用来补启动契约（参数模板 / 预编译命令）。本站仓库直接下载安装，
        // 没有适配器条目也照常部署启动，不再在这里拦下来。
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (settings.Launch.SingleInstance && LauncherProcess.IsRunningNoPump(_gameProcess))
        {
            SetLaunchHint(_text.Get("launchAlreadyRunning"));
            return;
        }

        int launchGeneration = ++_launchFlowGeneration;
        if (repo == CustomRepositoryId)
        {
            await LaunchCustomRepositoryAsync(fromButton);
            return;
        }

        var installedBefore = LauncherRuntime.InstalledFor(repo);
        string? installAction = RepositoryInstallAction(installedBefore, requestedVersion);
        var requiredExtras = new RequiredExtraPolicy();
        _forceStoppedByUser = false;
        _launchFlowStartedAt = DateTime.UtcNow;
        _launchHintSticky = false;   // 新的一次启动尝试：上一次的预检提示不再有效
        _launchHintOverride = null;
        _seriesSRetryAttempted = false;
        Interlocked.Exchange(ref _larpPipelinePeak, 0);
        var job = LauncherRuntime.Jobs.Start("launch", repo, repo);
        _launchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, job.Token);
        CancellationToken token = _launchCancellation.Token;
        _launchInFlight = true;
        RefreshContinueSaveCard();
        _launchJob = job;
        _launchFailureReported = false;
        string failureStage = "launch-preflight";
        bool openFullProfileSettingsAfterExit = false;
        bool askGraphicsAfterExit = false;
        TaskCompletionSource<GameRunExitOutcome>? benchmarkExitTcs = null;
        LaunchSessions.Attempt? attempt = null;
        bool memoryCleanedThisLaunch = false;
        bool lowMemoryWarnedThisLaunch = false;
        async Task PrepareMemoryAsync(string stageLabel, string nextStageText)
        {
            if (!memoryCleanedThisLaunch)
            {
                memoryCleanedThisLaunch = true;
                await CleanMemoryBeforeGameAsync(token, nextStageText).ConfigureAwait(true);
            }
            if (!lowMemoryWarnedThisLaunch && CheckLowMemoryHeadroom(job, stageLabel))
                lowMemoryWarnedThisLaunch = true;
        }
        try
        {
            // Measure before the stop action takes part of the button's width.
            if (fromButton && installAction is null) ExpandLaunchButton();
            UpdateForceStopButton();
            await BeginGameLaunchLoadingAsync(installAction);
            if (fromButton && installAction is null) await AwaitLaunchPaintAsync();
            token.ThrowIfCancellationRequested();
            // 每次启动前轻量对比云端契约（If-None-Match + 短超时）：有变更立刻更新，404/断网优雅沿用本地。
            await EnsureRepositoryCatalogAsync(job, token, installAction is null).ConfigureAwait(true);
            if (BlockedLaunchVersion(repo, requestedVersion) is { } blocked)
            {
                string reason = blocked.LauncherRequirementLabel(_text.Language);
                SetLaunchHint(reason);
                job.Finish(LauncherJobState.Failed, null, reason);
                return;
            }
            LogLaunchDiagnostics(job, repo, requestedVersion);

            // 启动前预检游戏路径（issue #39 / #43）：只查这份契约真的用到的路径。
            // 缺了当场提示去「设置 → 游戏目录」，绝不先把端口拉起来让它在终端里喊找不到游戏。
            bool oneClickLaunch = trial is not null || settings.Launch.OneClickLaunch;
            if (installAction is null && !await PreflightGamePathAsync(job, repo, adapter, requestedVersion).ConfigureAwait(true))
            {
                job.Finish(LauncherJobState.Failed, null, _launchHintOverride);
                return;
            }

            failureStage = "deploy-install";
            // A vanished local installation during catalog refresh must never turn
            // a replacement download into an implicit game launch.
            installAction ??= RepositoryInstallAction(LauncherRuntime.InstalledFor(repo), requestedVersion);
            using var cacheBatch = DownloadPackageCache.BeginBatch();
            var installed = await EnsureInstalledAsync(job, repo, requestedVersion, requiredExtras, token,
                () =>
                {
                    // A one-shot settings trial must never become a deployment or a repair.
                    if (trial is not null) throw new InvalidOperationException(_text.Get("recoverySelectionChanged"));
                    installAction ??= "launchDeployNow";
                })
                .ConfigureAwait(true);
            if (installed is null)
                return;
            settings = LauncherRuntime.Settings;
            if (installAction is not null)
            {
                token.ThrowIfCancellationRequested();
                RenderRepositorySelection();
                if (!oneClickLaunch)
                {
                    job.Finish(LauncherJobState.Done, installed);
                    await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                    UpdateLaunchAvailability();
                    bool needsCompileAfterDeploy = SupportsLaunchPrecompile(VersionFor(repo, installed.Version), adapter,
                        settings, repo, installed.Version) && settings.Precompile.OnLaunch && !ShadersReady(repo, installed.Version);
                    string deployNextText = needsCompileAfterDeploy
                        ? TextOrFallback("launchDeployCompleteCompileHint", "部署完成，请再次点击「编译着色器」")
                        : TextOrFallback("launchDeployCompleteLaunchHint", "部署完成，请再次点击「启动游戏」");
                    SetLaunchHintSticky(deployNextText);
                    ShowLauncherNotice("launch.nextStep", _text.Get("launchDeployNow"), deployNextText);
                    return;
                }

                // 一键启动开启：部署完成后自动校验游戏路径并继续预编译/启动流程。
                installAction = null;
                if (_inlineLaunchLoading) SetLaunchButtonState(starting: true);
                if (!await PreflightGamePathAsync(job, repo, adapter, installed.Version).ConfigureAwait(true))
                {
                    job.Finish(LauncherJobState.Failed, null, _launchHintOverride);
                    return;
                }
                StartStage(_text.Get("launchStarting"));
            }

            RepositoryVersion? installedContract = VersionFor(repo, installed.Version);
            if (installedContract is { ShaderCache: { Supported: true, Precompile: not null } }
                && settings.IsPrecompileUnsupported(repo, installed.Version))
            {
                settings.Precompile.Unsupported.Remove(repo);
                LauncherRuntime.Save();
            }
            bool canPrecompile = SupportsLaunchPrecompile(installedContract, adapter, settings, repo, installed.Version);
            bool shadersTranslated = ShadersReady(repo, installed.Version);
            // 翻译过一次不再翻译，但管线预热是另一件事：它得等端口攒出"已知管线"，所以有补跑窗口。
            bool pipelinesPending = false;
            if (settings.Precompile.OnLaunch && canPrecompile && shadersTranslated)
                pipelinesPending = PipelineWarmupPending(job, settings, repo, installed.Version);
            bool needsCompile = settings.Precompile.OnLaunch
                && canPrecompile && (!shadersTranslated || pipelinesPending);

            // 启动前预检缓存目录：建出来再试写一次，失败就带着完整路径说清是哪一步（issue #39 / #43）。
            failureStage = "launch-cache";
            if (!await PreflightCacheDirAsync(job, repo, installed).ConfigureAwait(true))
                return;
            failureStage = "launch-plan";

            // 先确保 extras 就绪再跑预编译：larp 需要 shader-replace/、D3D12/、vcrun 以及社区预置的
            // drawn-pipelines.txt 种子，Darner 也需要 mingw-runtime，缺文件时预编译会直接失败或空转。
            var checkedVersion = VersionFor(repo, installed.Version);
            if (!await EnsureExtrasAsync(job, installed, repo, requiredExtras, token).ConfigureAwait(true))
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(null);
                UpdateLaunchAvailability();
                return;
            }

            if (installedContract is { ShaderCache.Supported: false })
            {
                needsCompile = false;
                if (!settings.IsPrecompileUnsupported(repo, installed.Version))
                {
                    settings.MarkPrecompileUnsupported(repo, installed.Version);
                    LauncherRuntime.Save();
                    job.Log("云端契约声明该版本无需离线预编译，已跳过并直接启动游戏");
                }
            }
            else if (settings.Precompile.OnLaunch && canPrecompile && !needsCompile && shadersTranslated)
            {
                // extras 若刚合并了新的社区管线种子（drawn-pipelines.txt），索引指纹会变：复查一次是否需要补热。
                pipelinesPending = PipelineWarmupPending(job, settings, repo, installed.Version);
                needsCompile = pipelinesPending;
            }

            if (needsCompile)
            {
                failureStage = "precompile";
                await PrepareMemoryAsync("precompile", _text.Get("launchPrecompiling")).ConfigureAwait(true);
                var precompileOutcome = await CompileShadersAsync(job, adapter, settings, installed, token).ConfigureAwait(true);
                if (precompileOutcome == PrecompileOutcome.Aborted)
                    return;

                // 默认（未开启一键启动）时，按钮写着「编译着色器」且本次预编译真的成功完成，
                // 停在这里等待用户点「启动游戏」并给出明确提示；若开启一键启动或可选预编译失败/被跳过，则继续启动游戏。
                if (precompileOutcome == PrecompileOutcome.Succeeded && !shadersTranslated && !oneClickLaunch)
                {
                    job.Finish(LauncherJobState.Done);
                    await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                    // 编译完不写死一句「着色器已就绪」：构建 / 游戏路径 / 预热三段一起给，
                    // 缺游戏路径导致预热被跳过时，这里就不会再冒出「已就绪」（issue #43 第 4 条）。
                    UpdateLaunchHint();
                    UpdateLaunchAvailability();
                    string compileNextText = TextOrFallback("launchCompileCompleteLaunchHint", "着色器预编译完成，请再次点击「启动游戏」");
                    SetLaunchHintSticky(compileNextText);
                    ShowLauncherNotice("launch.nextStep", _text.Get("launchCompileShaders"), compileNextText);
                    return;
                }
            }

            // 若该移植仓库拥有专属 JSON 配置档且从未弹出过首次引导，在真正启动前弹出快速配置框；
            // 更新端口版本不清空已提示记录，仅卸载后重新部署才会再次引导；未匹配配置档的仓库永不弹窗。
            failureStage = "launch-plan";
            RepositoryVersion? contractVersion = VersionFor(repo, installed.Version);
            RepositoryRecord? repoRecord = ActiveRepositoryCatalog?.Find(repo);
            PortLaunchProfile? portProfile = LauncherPortProfiles.ResolveForRepo(
                repo, contractVersion, repoRecord, installed.PortDir);

            bool recheckExtras = needsCompile;
            if (trial is null && portProfile is not null && !settings.HasPortProfilePrompted(repo))
            {
                recheckExtras = true;
                PortProfileFirstLaunchAction firstLaunchAction =
                    await PromptPortProfileFirstLaunchAsync(job, repo, portProfile, installed.PortDir, installed.Version, token)
                        .ConfigureAwait(true);
                if (firstLaunchAction is PortProfileFirstLaunchAction.OpenFullSettings or PortProfileFirstLaunchAction.AskAi)
                {
                    openFullProfileSettingsAfterExit = firstLaunchAction == PortProfileFirstLaunchAction.OpenFullSettings;
                    askGraphicsAfterExit = firstLaunchAction == PortProfileFirstLaunchAction.AskAi;
                    job.Finish(LauncherJobState.Cancelled);
                    SetLaunchHint(null);
                    return;
                }
            }

            // 只在预编译、首次配置或目录刷新后复查。普通启动无需连续读取同一批运行库两次。
            if ((recheckExtras || !ReferenceEquals(checkedVersion, VersionFor(repo, installed.Version))) &&
                !await EnsureExtrasAsync(job, installed, repo, requiredExtras, token).ConfigureAwait(true))
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(null);
                UpdateLaunchAvailability();
                return;
            }

            token.ThrowIfCancellationRequested();
            StartStage(_text.Get("launchStarting"));

            // 有适配器才按它的取值修正参数；本站仓库没有适配器，参数保持原样。
            var planSettings = trial is null ? settings : trial.Matches(installed)
                ? trial.Project(settings, portProfile) : null;
            if (planSettings is null)
                throw new InvalidOperationException(_text.Get("recoverySelectionChanged"));
            var activeParams = planSettings.EffectiveParamsFor(repo);
            var corrected = adapter is null
                ? []
                : LauncherLaunch.ReconcileParams(adapter, activeParams);
            if (corrected.Count > 0 && adapter is not null)
            {
                job.Log($"参数已按 {adapter.Repo} 的取值修正：{string.Join("；", corrected)}", "warn");
                if (trial is null) LauncherRuntime.Save();
            }

            string gameExe = LauncherRuntime.GameExePath();
            string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
            // 启动契约：version.json 的 launch 优先，缺失字段再回落适配器；设置页的启动参数同步合并进去。
            LaunchPlan? plan = null;
            string contractError = string.Empty;
            if (contractVersion is not null)
                plan = LauncherLaunch.BuildContractLaunchPlan(contractVersion, planSettings, installed, adapter,
                    out contractError, applySidecars: trial is null);

            // An explicit protocol must never fall back to an older CLI template.
            plan ??= adapter is not null && contractVersion?.Requirement.AllowsLegacyFallback != false &&
                !LauncherPortRegistry.IsNerrNative(repo, installed.Version)
                ? LauncherLaunch.BuildLaunch(adapter, planSettings, installed, gameExe, cacheDir, applySidecars: trial is null)
                : null;

            if (plan is null)
            {
                ReportLaunchJobFailure(job, "launch-plan", contractError);
                await FailAsync(_text.Get("launchFailedTitle"),
                    contractError.Length > 0 ? contractError : _text.Get("launchNoLaunchContract"))
                    .ConfigureAwait(true);
                return;
            }

            if (plan.Exe.Length == 0 || !File.Exists(plan.Exe))
            {
                ReportLaunchJobFailure(job, "launch-executable", operation: "Missing");
                await FailAsync(_text.Get("launchFailedTitle"),
                    string.Format(CultureInfo.CurrentCulture, _text.Get("launchMissingExeFormat"), installed.PortDir))
                    .ConfigureAwait(true);
                return;
            }

            if (LauncherExe.IsXboxTitle(plan.Exe))
            {
                ReportLaunchJobFailure(job, "launch-executable", operation: "XboxTitle");
                await FailAsync(_text.Get("launchFailedTitle"), _text.Get("launchXboxTitleAsPort")).ConfigureAwait(true);
                return;
            }
            bool nerrNative = LauncherPortRegistry.IsNerrNative(repo, installed.Version);
            bool isLarpFamily = !nerrNative && (LauncherLarpLaunch.IsPackage(plan.Exe) || LauncherPortRegistry.IsLarpFamily(repo));
            var larpGpu = isLarpFamily ? LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect()) : null;
            if (!nerrNative)
            {
                plan = LauncherLarpLaunch.Prepare(plan, larpGpu, gameExe, LauncherPaths.DataDir);
                plan = LauncherLarpLaunch.ApplyRdna4Workaround(plan, repo, settings.Launch.Rdna4DisableUpscalerRepos);
            }
            var larpOutput = isLarpFamily ? new LauncherLarpLaunch.Output() : null;
            var mode = isLarpFamily ? await ChooseLarpModeAsync(plan, token) : LarpSafeMode.Choice.Automatic;
            if (mode == LarpSafeMode.Choice.Cancel)
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(_text.Get("launchCancelled"));
                return;
            }
            var checkedPlan = await RunSmartPreflightAsync(job, repo, installed, plan, mode, token);
            if (checkedPlan is null)
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(_text.Get("launchCancelled"));
                return;
            }
            bool temporaryFix = !ReferenceEquals(checkedPlan, plan);
            plan = checkedPlan;
            if (trial?.Conflict(portProfile, activeParams, plan) is { } conflict)
            {
                string option = portProfile?.FindOption(conflict)?.Label(_text.Language) ?? RecoveryLabel(conflict);
                string reason = string.Format(_text.Get("recoveryTrialConflict"), option);
                job.Finish(LauncherJobState.Cancelled, null, reason);
                await FailAsync(_text.Get("launchFailedTitle"), reason);
                return;
            }
            if (larpOutput is not null || LauncherNvidiaProfile.IsCandidatePort(repo, plan.Exe))
                await PrepareLarpShaderHeapAsync(plan, larpGpu, token, repo, job, interactive: true).ConfigureAwait(true);

            if (!temporaryFix && trial is null && !nerrNative && portProfile is null && activeParams.OverrideGameSettings)
            {
                var menuSynced = LauncherLaunch.SyncRuntimeMenuSettings(plan, activeParams, LauncherPaths.DataDir);
                if (menuSynced.Count > 0)
                    job.Log($"已同步 F1 菜单配置文件（防止旧保存覆盖启动参数）：{string.Join("；", menuSynced)}");
            }

            failureStage = "launch-save";
            string activeSlot = LauncherSaves.ActiveSlotFor(settings, repo);
            string runtimeSavesDir;
            if (settings.Saves.Profile > 0)
            {
                string home = LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, settings.Saves.Profile);
                if (!LauncherSaves.RouteProfile(plan.Env, home, LauncherVersionContract.PortEnvPrefix(plan.Exe)))
                {
                    await FailAsync(_text.Get("launchFailedTitle"), _text.Get("savesProfileUnavailable"));
                    return;
                }
                runtimeSavesDir = LauncherSaves.ProfileSaves(home);
            }
            else
            {
                runtimeSavesDir = LauncherSaves.ResolveRuntimeSavesDir(plan.Env, LauncherPaths.DataDir);
            }
            token.ThrowIfCancellationRequested();
            var pendingSave = LauncherSaves.ApplyPendingSlot(settings, repo, runtimeSavesDir,
                () => LauncherSettingsStore.Save(settings));
            if (pendingSave is { Ok: false })
            {
                if (!string.IsNullOrEmpty(pendingSave.DiagnosticReason))
                    job.Log($"存档同步被拦截（{pendingSave.FailureOperation ?? "unknown"} / {pendingSave.DiagnosticReason}）", "warn");
                ReportLaunchJobFailure(job, "launch-save", operation: pendingSave.FailureOperation);
                string guidance = SaveFailureGuidance(pendingSave.FailureOperation, pendingSave.Error);
                if (pendingSave.FailureOperation is "SaveConflict" or "SaveSourceMissing" or "SaveInvalid")
                {
                    bool skipped = await HandleRecoverableSaveFailureAsync(job, settings, repo, guidance, token)
                        .ConfigureAwait(true);
                    if (!skipped)
                        return;
                }
                else
                {
                    await FailAsync(_text.Get("launchFailedTitle"), guidance).ConfigureAwait(true);
                    return;
                }
            }
            if (pendingSave is { Ok: true })
                job.Log($"已从选中的来源同步存档：{activeSlot} → {runtimeSavesDir}");
            else if (settings.Saves.Profile == 0 && LauncherSaves.TryMigrateLegacySlot(settings, repo, runtimeSavesDir, pendingSave))
                job.Log($"已同步存档：{activeSlot} → {runtimeSavesDir}");

            await PrepareMemoryAsync("launch", _text.Get("launchStarting")).ConfigureAwait(true);
            // Capture the port's output so a refusal ("invalid value for --res", a missing
            // DLL) shows up in the console and the log instead of vanishing.
            failureStage = "launch-process";
            var gameJob = job;
            // Never let a one-shot experiment replace the player's recovery point.
            var recoveryCapture = trial is null && !temporaryFix && mode != LarpSafeMode.Choice.Safe
                && (!isLarpFamily || !LarpSafeMode.ExplicitlySafe(plan))
                ? CaptureRecoveryAsync(planSettings, installed, portProfile) : null;

            // 插件 Mod 与会话记账统一走 MainWindow.PluginSession：
            // ApplyMods → NotifyLaunching 在这里，NotifyStarted 在进程起来之后，NotifyExited 在退出监视里。
            attempt = await BeginPluginLaunchAsync(plan, repo, installed.Version, note => job.Log(note));
            if (!attempt.IsVisible || RequiredUpdateBlocking) throw new OperationCanceledException();
            token.ThrowIfCancellationRequested();

            job.Log($"启动：{plan.Exe}");
            job.Log($"参数：{LauncherLaunch.DescribeArgv(plan.Args)}");
            job.Log(plan.Env.Count == 0
                ? "环境：继承启动器进程"
                : "环境：" + string.Join("; ", plan.Env.Select(pair => pair.Key + "=" + pair.Value)));
            foreach (string note in plan.Notes)
                job.Log($"说明：{note}");
            job.Log($"工作目录：{plan.Workdir}");
            // 日志模式：输出照样回显到这里，同时多开一个命令行窗口显示同一份内容。
            bool showConsole = settings.Ui.LogMode;
            if (showConsole)
                job.Log("日志模式：命令行窗口已打开，输出会同时显示在那里");
            int scoutEpoch = Volatile.Read(ref _scoutEpoch);
            var scoutDispatcher = DispatcherQueue;
            bool CanSampleRun() => scoutEpoch == Volatile.Read(ref _scoutEpoch)
                && string.Equals(LauncherRuntime.Settings.Telemetry.ConsentState, "accepted", StringComparison.OrdinalIgnoreCase);
            var benchmarkFpsObserver = new FallbackFpsCollector();
            // stdout may arrive synchronously before TrackGameRunAsync installs the real gate.
            benchmarkFpsObserver.AttachActivityGate(static () => false);
            DateTimeOffset runStartedAt = DateTimeOffset.UtcNow;
            string runVersion = installed.Version;
            benchmarkExitTcs = new TaskCompletionSource<GameRunExitOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            int gameGeneration = _stageGeneration;
            var settingsRun = attempt.Settings;
            var startedProcess = LauncherExe.StartTracked(plan.Exe, plan.Args, plan.Workdir,
                LarpSafeMode.EnvironmentFor(plan, mode),
                line =>
                {
                    if (larpOutput is not null && LarpSafeMode.IsBanner(line))
                        scoutDispatcher.TryEnqueue(() => ConfirmGameSafeMode(settingsRun));
                    larpOutput?.Observe(line);
                    if (CanSampleRun()) benchmarkFpsObserver.ObserveText(line);
                    gameJob.LogGameOutput(line);
                    // 游戏自己在启动阶段也会打进度（着色器缓存、管线预热），一起塞进加载动画。
                    ApplyGameStartupLine(line, gameGeneration);
                }, showConsole);
            if (nerrNative)
            {
                attempt.AttachWrapper(startedProcess);
                // Nerr.exe may exit or minimize as soon as the game opens. A preparation-only
                // larp.exe has no game window. Keep the wrapper cancellable during setup.
                UpdateForceStopButton();
                var game = await ObserveNerrGameAsync(startedProcess, installed.PortDir, token).ConfigureAwait(true);
                if (game is null || !ReferenceEquals(_gameProcess, startedProcess) || token.IsCancellationRequested)
                {
                    game?.Dispose();
                    token.ThrowIfCancellationRequested();
                    if (!_forceStoppedByUser && ReferenceEquals(_gameProcess, startedProcess)
                        && !_closeRequests.Requested(startedProcess))
                        throw new IOException(_text.Language switch
                        {
                            "en" => "No game window was detected. Check Nerr's preparation log before retrying.",
                            "ja" => "ゲーム画面を確認できません。Nerr の準備ログを確認してから再試行してください。",
                            "zh-TW" or "zh-Hant" => "未偵測到遊戲視窗。請檢查 Nerr 的準備記錄後再試。",
                            _ => "未检测到游戏窗口，请检查 Nerr 的准备日志后重试。"
                        });
                    job.Finish(LauncherJobState.Cancelled);
                    return;
                }
                startedProcess = game;
                runStartedAt = DateTimeOffset.UtcNow;
            }
            attempt.AttachGame(startedProcess, startedProcess.Id);
            var reportAttempt = attempt;
            if (nerrNative) job.Log("已识别 Nerr Native 游戏窗口。");
            // 进程一拉起即挂载遥测采集，避免启动期崩溃被记录成 0 秒，同时通过 benchmarkExitTcs 接收真实退出码与脱敏崩溃原因。
            var metricsWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sampler = LauncherBenchmarkCollector.TrackGameRunAsync(
                startedProcess,
                repo,
                installed.Version,
                LauncherLaunch.DescribeArgv(plan.Args),
                CanSampleRun,
                _lifetime.Token,
                benchmarkFpsObserver,
                plan.Env,
                activeParams,
                runStartedAt,
                benchmarkExitTcs.Task,
                feedback => scoutDispatcher.TryEnqueue(() =>
                    ShowScoutCaptureFeedback(feedback, launchGeneration, scoutEpoch)),
                payload =>
                {
                    if (!scoutDispatcher.TryEnqueue(async () =>
                    {
                        try { await RecordPersonalMetricsAsync(reportAttempt, payload, CanSampleRun); }
                        catch (Exception error) { LauncherLog.Write("reports", error.GetType().Name); }
                        finally { metricsWritten.TrySetResult(); }
                    })) metricsWritten.TrySetResult();
                    return metricsWritten.Task;
                });
            // The sampler can return without a sample, or post a sample then upload it.
            // Never let an upload own the deadline for the local write.
            reportAttempt.LocalMetrics = Task.WhenAny(metricsWritten.Task, sampler);
            UpdateForceStopButton();
            if (!LauncherSettingsStore.TryRecordLaunch())
                LauncherLog.Write("launch", "游戏已启动，本次启动统计未保存。");
            _ = LauncherTelemetryClient.ReportGameLaunchAsync(repo, LauncherBuildInfo.DisplayVersion, CancellationToken.None);
            job.SetProgress(100, "started", plan.Exe);
            job.Finish();

            // 等游戏自己的窗口出来再收起动画；进程提前退出或超时就照常收尾。
            var windowObservation = await ObserveStartupWindowAsync(startedProcess, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            bool exitedBeforeWindow = windowObservation == StartupWindowObservation.ExitedBeforeWindow;
            if (CanSampleRun()) benchmarkFpsObserver.StartupWindow = windowObservation;
            if (!ReferenceEquals(_gameProcess, startedProcess))
            {
                benchmarkExitTcs?.TrySetResult(new GameRunExitOutcome(null, _forceStoppedByUser, string.Empty));
                return;
            }
            if (!exitedBeforeWindow && !_forceStoppedByUser)
                LauncherSettingsStore.RecordLaunchedDirectory(repo, installed.PortDir);
            await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (!_closeRequests.Requested(startedProcess))
            {
                SetLaunchHint(_text.Get("launchRunning"));
                MinimizeToTaskbarForGame();
            }
            _ = WatchGameExitAsync(attempt, plan, repo, larpOutput, larpGpu,
                larpRetried: false,
                benchmarkExitTcs: benchmarkExitTcs,
                benchmarkFpsObserver: benchmarkFpsObserver, exitedBeforeWindow: exitedBeforeWindow, runVersion: runVersion,
                runContract: contractVersion, runPortDir: installed.PortDir,
                recoveryCapture: windowObservation == StartupWindowObservation.Seen ? recoveryCapture : null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || failureStage != "deploy-install")
        {
            attempt?.AbortPreparation();
            benchmarkExitTcs?.TrySetResult(new GameRunExitOutcome(null, true, string.Empty));
            job.Finish(LauncherJobState.Cancelled);
            await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
            SetLaunchHint(_text.Get(_forceStoppedByUser ? "launchForceStopped" : "launchCancelled"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or HttpRequestException or InvalidDataException
                                          or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            attempt?.AbortPreparation();
            if (job.State != LauncherJobState.Done)
                ReportLaunchJobFailure(job, error is OperationCanceledException ? "deploy-download" : failureStage,
                    error: error, operation: error is OperationCanceledException ? "Timeout" : null);
            benchmarkExitTcs?.TrySetResult(new GameRunExitOutcome(null, _forceStoppedByUser, string.Empty));
            job.Finish(LauncherJobState.Failed, null, error.Message);
            await FailAsync(_text.Get("launchFailedTitle"), error.Message).ConfigureAwait(true);
        }
        finally
        {
            EnsureStartupWatcher(attempt);
            _launchInFlight = false;
            ResumeDeferredContentCheck();
            if (_resumeSilentUpdate) ResumeSilentUpdate();
            _forceStoppedByUser = false;
            _launchJob = null;
            _launchFlowStartedAt = null;
            _launchCancellation?.Dispose();
            _launchCancellation = null;
            if (job.State is LauncherJobState.Running)
                job.Finish(LauncherJobState.Failed);
            if (!_closed)
            {
                StopStage();
                await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                if (!_closed)
                {
                    UpdateLaunchAvailability();
                    UpdateForceStopButton();
                    OpenPreflightDestination(job);
                    if (openFullProfileSettingsAfterExit)
                        OpenLaunchParamsSettingsForRepo(repo);
                    else if (askGraphicsAfterExit && LauncherAuth.IsSignedIn)
                    {
                        FlushToolPalette();
                        AiChatDrawer.OpenGraphicsQuestion(repo, _text.Language, LaunchButton, _reduceMotion);
                    }
                }
            }
        }
    }

    /// <summary>
    /// 首次启动专属配置档引导弹窗：保持游戏载入动画与状态在后台持续运行，
    /// 仅当用户选择「前往完整专项设置」时收起载入态并跳转到「设置 → 启动参数」。
    /// </summary>
    private async Task<PortProfileFirstLaunchAction> PromptPortProfileFirstLaunchAsync(
        LauncherJob job, string repo, PortLaunchProfile profile, string? installDir, string build, CancellationToken token)
    {
        if (_closed || Root.XamlRoot is not { } xamlRoot)
            return PortProfileFirstLaunchAction.SkipAndLaunch;

        StartStage(TextOrFallback("portProfileFirstLaunchWaitingStatus", "等待确认首次启动配置"));

        PortProfileFirstLaunchResult result;
        using (EnterPreLaunchDialogScope())
        {
            try
            {
                var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
                    _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
                result = await PortProfileFirstLaunchDialog.ShowAsync(
                    xamlRoot,
                    repo,
                    profile,
                    LauncherRuntime.Settings,
                    _text,
                    theme,
                    DispatcherQueue,
                    token,
                    AttachDialogBackSound,
                    installDir, build, reduceMotion: _reduceMotion).ConfigureAwait(true);
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException
                                              or InvalidOperationException)
            {
                if (_closed)
                    return PortProfileFirstLaunchAction.SkipAndLaunch;
                token.ThrowIfCancellationRequested();
                LauncherLog.Write("launch", $"首次专项配置弹窗未能打开（{profile.Id}）：{error.Message}");
                job.Log($"首次专项配置弹窗未能打开（{error.Message}），本次按默认配置直接启动", "warn");
                return PortProfileFirstLaunchAction.SkipAndLaunch;
            }
        }

        if (_closed)
            return PortProfileFirstLaunchAction.SkipAndLaunch;
        token.ThrowIfCancellationRequested();

        if (result.SaveWarning is { Length: > 0 } warning)
            job.Log($"专项配置写入警告（{profile.Id}）：{warning}", "warn");

        switch (result.Action)
        {
            case PortProfileFirstLaunchAction.AskAi:
                job.Log("已暂停启动，打开 AI 画质咨询。");
                break;
            case PortProfileFirstLaunchAction.SaveAndLaunch:
                job.Log($"首次专项配置（{profile.Id}）：已保存 {result.SavedCount} 项改动并继续启动");
                break;
            case PortProfileFirstLaunchAction.OpenFullSettings:
                job.Log($"首次专项配置（{profile.Id}）：用户选择前往完整专项设置，暂缓本次启动");
                break;
            default:
                job.Log($"首次专项配置（{profile.Id}）：用户选择暂不设置，直接启动");
                break;
        }
        return result.Action;
    }

    /// <summary>收起主页浮层并直接打开「设置 → 启动参数」到指定仓库的专项配置页。</summary>
    private void OpenLaunchParamsSettingsForRepo(string repo)
    {
        if (_closed)
            return;

        var settings = LauncherRuntime.Settings;
        if (!string.Equals(settings.Ui.SelectedRepo, repo, StringComparison.OrdinalIgnoreCase))
        {
            settings.Ui.SelectedRepo = repo;
            LauncherRuntime.Save();
        }
        RepositoryPickerPanel.Dismiss();
        SetMainInteractive(false);
        try
        {
            PreferencesPane.Open(LaunchButton, SuppressPageMotion, _text.Get, "launchParams");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("ui", $"打开专项启动参数设置页失败：{error.Message}");
            RefreshMainInteractive();
            UpdateFocusTargets();
        }
    }

    /// <summary>打开仓库面板（没选仓库时点击启动按钮就是这一步）。</summary>
    private void OpenRepositoryPicker()
    {
        RepositoryPicker.FocusTargetButton.Focus(FocusState.Keyboard);
        SuppressNextRepositoryPickerOpenSound();
        RepositoryPickerPanel.Show(SelectedRepository);
    }

    /// <summary>
    /// 部署段：把选中仓库的（选中或最新）版本下到一个按仓库 / 版本 / 构建隔离的目录，
    /// 校验通过后登记，同时补一条旧版启动路径需要的 InstalledPort。
    /// </summary>
    private async Task<InstalledPort?> EnsureInstalledAsync(LauncherJob job, string repo,
        string wanted, RequiredExtraPolicy requiredExtras, CancellationToken token, Action onDeployment)
    {
        var settings = LauncherRuntime.Settings;
        var installed = LauncherRuntime.InstalledFor(repo);
        string targetVersion = wanted.Length > 0 ? wanted : installed?.Version ?? string.Empty;
        var download = new RepositoryDownloadTrace(VersionFor(repo, targetVersion)?.Name);
        bool needsInstall = RepositoryInstallAction(installed, wanted) is not null;
        if (!needsInstall)
        {
            bool retired = VersionFor(repo, targetVersion) is { Retired: true };
            if (!retired && !installed!.IsAdopted) return installed;
            using var check = LauncherRuntime.UpdateCoordinator.Track("verify", _text.Get("launchVerifying"),
                $"{repo} {targetVersion}", isUpdate: false, canCancel: false, parent: token);
            var verified = await LauncherRepositoryRegistration.VerifyCurrentAsync(
                ActiveRepositoryCatalog, installed!, repo, targetVersion, token);
            check.Complete(verified is not null, verified is null ? _text.Get("taskCenterVerifyFailed") : null);
            if (verified is not null) return verified;
            if (retired)
            {
                const string localInvalid = "已下架版本的本地文件未通过校验，无法启动。请重新选择仓库版本或重新安装。";
                ReportLaunchJobFailure(job, "deploy-install", localInvalid, operation: "NoVersion", download: download);
                job.Log(localInvalid, "error");
                await FailAsync(_text.Get("launchDeployFailedTitle"), localInvalid).ConfigureAwait(true);
                return null;
            }
            // A damaged imported executable may still be repaired from the catalog.
            wanted = targetVersion;
        }

        // A same-version repair also follows the deployment / one-click setting.
        onDeployment();
        // A repair can be discovered after the initial launch checks.
        if (_inlineLaunchLoading && _buttonInstallAction is null)
            SetLaunchButtonState(starting: true, "launchDeployNow");
        string action = _text.Get(RepositoryInstallAction(installed, wanted) ?? "launchDeployNow");
        StartStage(action);
        int downloadGeneration = _stageGeneration;
        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        var progress = new RepositoryProgress(value =>
        {
            if (downloadGeneration != _stageGeneration || _closed || token.IsCancellationRequested ||
                !ReferenceEquals(_launchJob, job) || job.State != LauncherJobState.Running)
                return;
            double? stagePercent = LaunchProgressPresentation.StagePercent(value.Received, value.Total);
            string text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchDownloadingFormat"),
                LauncherPaths.FormatBytes(value.Received), LauncherPaths.FormatBytes(value.Total));
            text = LauncherConnectionText.WithTransfer(_text.Language, text, value);
            job.SetProgress((stagePercent ?? 0) / 100 * DeployBandEnd, action, text);
            UpdateStageCaption(text, stagePercent);
        });

        RepositoryInstallResult result;
        bool deploymentCancelled = false;
        InstalledBuild? local;
        InstalledPort? registered = null;
        void Register(InstalledBuild build) =>
            registered = LauncherRepositoryRegistration.Commit(build, select: true, resetExtras: true);
        using (await LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync(repo, token))
        {
            local = await LauncherRepositoryInstall.FindVerifiedLocalAsync(ActiveRepositoryCatalog, LauncherRuntime.Settings,
                repo, wanted, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (local is not null) Register(local);
        }
        if (local is not null)
            result = new RepositoryInstallResult(RepositoryInstallFailure.None, string.Empty, local)
                { Stage = RepositoryInstallStage.SettingsRegistered };
        else
        {
            using var unifiedDeployBatch = BeginUnifiedDownloadBatch();
            RepositoryCatalog catalog;
            try
            {
                catalog = await downloader.FetchCatalogAsync(token, allowOffline: false).ConfigureAwait(true);
                _repositoryCatalog = catalog;
                LauncherRuntime.RepositoryCatalog = catalog;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                              or TaskCanceledException or UnauthorizedAccessException)
            {
                token.ThrowIfCancellationRequested();
                ReportLaunchJobFailure(job, "deploy-catalog", error: error,
                    operation: error is OperationCanceledException ? "Timeout" : null, download: download);
                await FailAsync(_text.Get("launchDeployFailedTitle"), error.Message).ConfigureAwait(true);
                return null;
            }
            string repoLabel = repo.Contains('/') ? repo.Split('/')[^1] : repo;
            using var coordTask = LauncherRuntime.UpdateCoordinator.Track("repo", repoLabel, wanted ?? string.Empty, repo,
                isUpdate: false, parent: token);
            _buttonDownloadId = coordTask.Id;
            using var downloadScope = LauncherDownloadGate.Bind(coordTask.Id);
            coordTask.ReportStatus(_text.Get("workshopDownloading"));
            using var coordCts = CancellationTokenSource.CreateLinkedTokenSource(token, coordTask.Token);
            var combinedProgress = new Progress<(long Received, long Total)>(p =>
            {
                coordTask.ReportBytes(p.Received, p.Total);
                progress.Report(p);
            });
            try
            {
                result = await LauncherRepositoryInstall
                    .InstallAsync(catalog, settings, downloader, repo, wanted, LauncherAuth.AccessToken,
                        combinedProgress, coordCts.Token, download, deferMods: true,
                        acquireWriteLock: () =>
                        {
                            coordTask.ReportStatus(_text.Get("updatesInstalling"));
                            return LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync(repo, coordCts.Token);
                        }, commitSettings: Register)
                    .ConfigureAwait(true);
                coordTask.Complete(result.Ok, result.Ok ? _text.Get("updatesDone") : result.Message);
                deploymentCancelled = coordTask.Token.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (coordTask.Token.IsCancellationRequested && !token.IsCancellationRequested)
            {
                coordTask.Cancelled(_text.Get("consoleStateCancelled"));
                job.Finish(LauncherJobState.Cancelled);
                return null;
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                coordTask.Complete(false, error.Message);
                // Preserve the in-flight trace before outer job cleanup loses the asset and route.
                ReportLaunchJobFailure(job, "deploy-download", error: error, operation: "Timeout", download: download);
                throw;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                coordTask.Cancelled(_text.Get("consoleStateCancelled"));
                throw;
            }
            catch (Exception error)
            {
                coordTask.Complete(false, error.Message);
                throw;
            }
        }
        if (!result.Ok)
        {
            if (result.Failure != RepositoryInstallFailure.Settings) token.ThrowIfCancellationRequested();
            string stage = result.Failure is RepositoryInstallFailure.Network or RepositoryInstallFailure.Quota
                or RepositoryInstallFailure.Authorization ? "deploy-download" : "deploy-install";
            if (result.Failure != RepositoryInstallFailure.MirrorQuota)
                ReportLaunchJobFailure(job, stage, result.Message, error: result.Cause, operation: result.Failure.ToString(), download: download);
            job.Log(result.Message, "error");
            await FailAsync(_text.Get("launchDeployFailedTitle"), DescribeInstallFailure(result), result.PublicDownload404)
                .ConfigureAwait(true);
            return null;
        }

        if (local is not null) token.ThrowIfCancellationRequested();
        if (!token.IsCancellationRequested && !deploymentCancelled && !_closed)
        {
            _buttonDownloadId = null;
            ShowInstallProgress(_text.Get("launchVerifying"), 100);
            StartStage(_text.Get("launchVerifying"));
            job.SetProgress(VerifyBandEnd, "校验通过", result.Build?.Directory ?? string.Empty);
        }

        var port = registered ?? throw new IOException("仓库安装登记未完成");
        settings = LauncherRuntime.Settings;
        // 更新版本后按契约与本地已有缓存判断是否可直接复用，避免无谓提示重跑着色器。
        bool unsupported = VersionFor(repo, port.Version) is { ShaderCache.Supported: false };
        if (unsupported || (settings.Precompile.CacheMode != "perPort" && HasReusableLocalCache(settings, repo)))
        {
            if (!LauncherRepositoryRegistration.TryMarkCache(port, settings, unsupported))
                job.Log("仓库已安装，着色器状态未保存，下次启动时重新检查", "warn");
            else if (!unsupported)
                job.Log($"本地缓存已有可复用的着色器产物（{PrecompileDirectories(settings, repo).Cache}），升级版本后无需重跑着色器预编译");
        }
        token.ThrowIfCancellationRequested();

        // 装完立刻对齐选择并落盘：即使后续用户取消可选组件安装，主按钮与副标题也与磁盘实际装好的版本保持一致。
        RepositoryPickerPanel.AdoptSelection(repo, port.Version);
        _pluginHost?.NotifyModBridgeChanged();
        _pluginHost?.Events.RaiseRepositoryChanged(repo, repo);
        UpdateLaunchAvailability();

        // 部署登记已完成。取消补装只结束本次启动，保留已安装的端口供下次修复。
        if (deploymentCancelled)
        {
            job.Finish(LauncherJobState.Cancelled);
            return null;
        }
        if (!await EnsureExtrasAsync(job, port, repo, requiredExtras, token, local == null ? result.Build : null).ConfigureAwait(true))
        {
            job.Finish(LauncherJobState.Cancelled);
            return null;
        }

        return port;
    }

    /// <summary>
    /// 没有适配器时的启动计划：直接跑下载下来的可执行文件，工作目录就是安装目录，
    /// 着色器缓存目录通过 cacheDir 环境变量带进去（与适配器路径保持同一套约定）。
    /// </summary>
    private static LaunchPlan BuildRepositoryLaunch(InstalledPort installed, string cacheDir)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (cacheDir.Length > 0)
            env["cacheDir"] = cacheDir;

        return new LaunchPlan
        {
            Exe = Path.Combine(installed.PortDir, installed.Exe),
            Workdir = installed.PortDir,
            Env = env,
        };
    }

    private string DescribeInstallFailure(RepositoryInstallResult result) => result.Failure switch
    {
        RepositoryInstallFailure.Quota => LauncherAuth.IsSignedIn
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryQuotaFormat"), result.RetryAfterSeconds)
            : $"{string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryQuotaFormat"), result.RetryAfterSeconds)} {_text.Get("repositoryQuotaGuestHint")}",
        RepositoryInstallFailure.Authorization => _text.Get("repositoryAuthExpired"),
        RepositoryInstallFailure.NoBuild => _text.Get("repositoryBuildNoMatch"),
        _ => result.Message.Length > 0 ? result.Message : _text.Get("launchNoDeploySource"),
    };

    private enum PrecompileOutcome
    {
        Aborted,
        Succeeded,
        Skipped,
    }

    /// <summary>
    /// 着色器段：进度来自预编译进程的控制台回执（文件 12 / 345 这类计数），
    /// 汇总到按钮进度的 30–95 之间。
    /// </summary>
    private async Task<PrecompileOutcome> CompileShadersAsync(LauncherJob job, LauncherAdapter? adapter, LauncherSettings settings,
        InstalledPort installed, CancellationToken token)
    {
        string repo = installed.Repo;
        StartStage(_text.Get("launchPrecompiling"));
        job.SetProgress(VerifyBandEnd, "编译着色器");

        // 没有游戏目录就没法预热：契约里的 {gameDir} 会展开成空串，参数变成
        // `preload --all`，端口立刻报「no paths given and none configured」然后退出 0。
        // 那样既没预热、又会被当成「已完成」，用户看到的就是「一闪就显示可游玩」。
        // 只对**真的引用了游戏路径**的端口这么判：不需要外部游戏的端口照样预热，
        // 不能因为用户没配游戏目录就把一件本来能做的事跳过（issue #39 复现步骤第 4 条）。
        RepositoryVersion? version = VersionFor(repo, installed.Version);
        PrecompilePlan? contract = null;
        if (version is not null && version.ShaderCache.Supported && version.ShaderCache.Precompile is not null)
        {
            contract = LauncherLaunch.BuildContractPrecompilePlan(version, settings, installed, adapter,
                out string contractError);
            if (contract is null && contractError.Length > 0)
                job.Log("预编译契约不可用：" + contractError, "warn");
        }

        // 这份预编译契约到底要不要游戏路径：契约里写了 {gameExe}/{gameDir} 才需要。
        // 拿不到契约（走适配器兜底）时按老规矩保守处理 —— 适配器模板里的占位符到这一步已经被
        // 展开掉了，没法再判断一次。
        bool warmupNeedsGame = contract is not null
            ? version is not null && LauncherVersionContract.PrecompileNeedsGamePath(version)
            : true;
        if (warmupNeedsGame && !LauncherRuntime.GameReady())
        {
            job.Log("未设置游戏目录，跳过着色器预热（在「设置 → 游戏目录」里指定后会自动补上）", "warn");
            UpdateStageCaption("未设置游戏目录，跳过着色器预热");
            // 这里不能算「已就绪」：ShadersReady 保持 false，状态行因此显示「着色器未预热（缺游戏目录）」。
            return PrecompileOutcome.Skipped;
        }

        if (contract is null)
        {
            if (adapter is null || version?.AllowsAdapterPrecompile == false ||
                LauncherPortRegistry.IsNerrNative(repo, installed.Version))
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
                    settings.MarkPrecompileUnsupported(repo, installed.Version);
                    LauncherRuntime.Save();
                    job.Log($"该版本声明不支持着色器缓存，已记为「无需预热」，后续启动直接进游戏");
                }
                return PrecompileOutcome.Skipped;
            }

            var support = LauncherPrecompile.Support(adapter);
            if (!support.Supported)
            {
                job.Log(support.Reason + "（本次跳过着色器预热）", "warn");
                return PrecompileOutcome.Skipped;
            }
        }

        double band = ShaderBandEnd - VerifyBandEnd;
        var stageStartedAt = DateTime.UtcNow;
        int shaderGeneration = _stageGeneration;
        using var shaderTask = LauncherRuntime.UpdateCoordinator.Track("shader", _text.Get("launchPrecompiling"),
            $"{repo} {installed.Version}", isUpdate: false, parent: token);
        using var shaderCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, shaderTask.Token);
        token = shaderCancellation.Token;
        var progress = new Progress<PrecompileProgress>(value =>
        {
            if (shaderGeneration != _stageGeneration || _closed || token.IsCancellationRequested ||
                !ReferenceEquals(_launchJob, job) || job.State != LauncherJobState.Running)
                return;
            double percent = VerifyBandEnd + band * Math.Clamp(value.Percent, 0, 100) / 100;
            // 着色器计数（N shaders in the cache）优先：它才是端口真正在推进的那个数。
            // 管线阶段优先：着色器翻译完之后，才是这段几万条管线的活。
            string text;
            if (value.PipelineTotal > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"),
                    value.Pipelines, value.PipelineTotal);
                if (value.MinutesLeft is { } minutes)
                    text += " · " + string.Format(CultureInfo.CurrentCulture, _text.Get("launchMinutesLeft"), minutes);
            }
            else if (value.Shaders > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderCountFormat"), value.Shaders);
            }
            else if (value.Total > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), value.Current, value.Total);
            }
            else
            {
                text = value.Current > 0
                    ? string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), value.Current, value.Current)
                    : _text.Get("launchPrecompiling");
            }
            // 没有数字的行不能把已经显示的计数冲掉。
            // 端口一分多钟才跳一次计数；没有数字的行（"Preloading shaders…" 之类）不能把已经显示的
            // 「已完成 N」冲掉，否则看起来像退回了「正在启动预编译进程」。
            if (value.PipelineTotal > 0 || value.Pipelines > 0 || value.Shaders > 0 || value.Total > 0 || value.Current > 0)
            {
                double? shown = value.PipelineTotal > 0
                    ? LaunchProgressPresentation.StagePercent(value.Pipelines, value.PipelineTotal)
                    : value.Shaders > 0 ? null : LaunchProgressPresentation.StagePercent(value.Current, value.Total);
                UpdateStageCaption(text, shown);
            }
            shaderTask.ReportStatus(text, value.Percent);
            job.SetProgress(percent, "编译着色器", text);

        });

        if (contract is not null && LauncherLarpLaunch.IsPackage(contract.Exe))
        {
            var larpGpu = LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect());
            await PrepareLarpShaderHeapAsync(contract.Exe, contract.Args, contract.Workdir, larpGpu, token)
                .ConfigureAwait(true);
        }

        // 日志模式：预编译进程自己开命令行窗口，输出直接给它，不再拉到启动器面板里。
        bool showConsole = settings.Ui.LogMode;
        string targetCacheDir = contract is not null && contract.CacheDir.Length > 0
            ? contract.CacheDir
            : LauncherPrecompile.PortCacheDir(settings, repo);
        // 开跑前先打未完成标记：中途取消或崩溃会把它留在磁盘上，避免半成品被当成「已完成」。
        LauncherPipelineWarmup.MarkIncomplete(targetCacheDir,
            shaders: !settings.ShadersUsable(repo, installed.Version),
            pipelines: true);
        // 第三项曾经是 CacheDir，被当成退出码打进日志（"预编译进程退出码 C:\…\home\cache"），
        // 现场只能猜那一趟到底跑没跑。真正的退出码在第四项里。
        var precompileResult = contract is not null
            ? await LauncherPrecompile.RunPlanAsync(job, contract, token, progress, showConsole).ConfigureAwait(true)
            : await LauncherPrecompile.RunAsync(job, adapter!, settings, installed,
                LauncherRuntime.GameExePath(), token, progress, showConsole).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        bool ok = precompileResult.Ok;
        if (!ok) shaderTask.Complete(false, precompileResult.Error);
        string error = precompileResult.Error;
        string cacheDir = precompileResult.CacheDir;
        string exitText = precompileResult.ExitCode is { } code
            ? code.ToString(CultureInfo.InvariantCulture)
            : "未启动";
        // 退出码写进日志：以前端口自己报错退出 0，我们当成功，界面上什么都不留。
        job.Log($"预编译进程退出码 {exitText}（缓存 {cacheDir}）", "info");
        if (!ok)
        {
            // 用户按 Esc 取消不是失败：不弹错误框，状态交给流程的 finally 收尾。
            if (token.IsCancellationRequested)
                return PrecompileOutcome.Aborted;
            // 预编译是优化而不是启动前置条件：默认记 warn 并继续启动游戏，不把「已预热」写进状态；
            // 只有契约显式声明 requireBeforeLaunch=true 时才拦住启动。
            bool requireBeforeLaunch = contract?.RequireBeforeLaunch == true;
            if (requireBeforeLaunch)
            {
                ReportLaunchJobFailure(job, "precompile", error, error: precompileResult.Cause,
                    exitCode: precompileResult.ExitCode, operation: "Required");
                await FailAsync(_text.Get("launchFailedTitle"), error).ConfigureAwait(true);
                return PrecompileOutcome.Aborted;
            }
            // An optional compiler failure does not consume a subsequent launch failure.
            if (ReferenceEquals(_launchJob, job) && !_closed && !_forceStoppedByUser && job.State != LauncherJobState.Cancelled)
                ReportLaunchFailure("precompile", error, error: precompileResult.Cause,
                    exitCode: precompileResult.ExitCode, repo: repo,
                    operation: "Optional",
                    elapsedSeconds: (DateTime.UtcNow - stageStartedAt).TotalSeconds);
            job.Log($"预编译未完成（{error}），本次跳过预编译并继续启动游戏（下次启动会自动重试）", "warn");
            return PrecompileOutcome.Skipped;
        }

        LauncherPrecompile.RecordCompletion(settings, installed,
            cacheDir.Length > 0 ? cacheDir : targetCacheDir, stageStartedAt,
            (line, level) => job.Log(line, level), contract);
        LauncherRuntime.Save();
        shaderTask.Complete();
        return PrecompileOutcome.Succeeded;
    }

    /// <summary>每次启动前并发轻量对比云端仓库目录与端口专项配置档：有变更就刷新本地快照，304 零开销复用，404/断网沿用本地。</summary>
    private async Task EnsureRepositoryCatalogAsync(LauncherJob job, CancellationToken token, bool alreadyInstalled)
    {
        RepositoryCatalog? current = ActiveRepositoryCatalog;
        _repositoryCatalog = current;

        // Only an installed, selected version can skip the two cloud probes. Reuse
        // the normal fallback and keep the compatibility and ownership checks below.
        if (alreadyInstalled && LauncherOnlineStatus.Current.Mode == OnlineMode.Offline)
        {
            _repositoryCatalog ??= await Task.Run(() => LauncherRepositoryContractCache.LoadOffline(), token);
            token.ThrowIfCancellationRequested();
            // The engine reads the shared catalog directly. A concurrent online
            // refresh always wins over an older disk snapshot.
            LauncherRuntime.RepositoryCatalog ??= _repositoryCatalog;
            return;
        }

        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        Task<CatalogRefreshResult> repoTask = downloader.RefreshCatalogIfChangedAsync(
            current, token, RepositoryDownloader.DefaultLaunchRefreshTimeout);
        Task<PortProfileCatalogRefreshResult> profileTask = LauncherPortProfiles.RefreshCloudCatalogIfChangedAsync(
            LauncherHttpAccess.Client, token, LauncherPortProfiles.DefaultCloudRefreshTimeout, markAutoRefresh: true);
        await Task.WhenAll(repoTask, profileTask).ConfigureAwait(true);

        CatalogRefreshResult result = await repoTask.ConfigureAwait(true);
        PortProfileCatalogRefreshResult profileResult = await profileTask.ConfigureAwait(true);

        if (result.Catalog is not null)
        {
            _repositoryCatalog = result.Catalog;
            LauncherRuntime.RepositoryCatalog = result.Catalog;
        }

        if (result.Updated && current is not null)
            job.Log("检测到云端仓库契约更新，已同步最新配置");
        else if (result.UsedFallback && !string.IsNullOrWhiteSpace(result.Error))
            job.Log(result.Catalog is not null
                ? $"云端契约对比未成功（{result.Error}），继续使用本地契约"
                : $"云端契约读取失败（{result.Error}），且无本地契约快照", "warn");

        if (profileResult.Updated)
            job.Log($"检测到云端端口专项配置档更新，已同步 {profileResult.ProfileCount} 套配置");
    }

    private RepositoryVersion? VersionFor(string repo, string version) =>
        ActiveRepositoryCatalog?.Find(repo)?.Versions.FirstOrDefault(item =>
            string.Equals(item.Name, version, StringComparison.OrdinalIgnoreCase));

    /// <summary>展开契约用的路径上下文：安装目录、游戏目录、缓存、数据目录、仓库 slug 与设置参数。</summary>
    private static VersionContractContext BuildContractContext(InstalledPort installed, RepositoryVersion? version = null) =>
        LauncherLaunch.BuildContractContext(installed, LauncherRuntime.Settings, version);

    // ---------------------------------------------------------------- 端口的可选组件（extras）

    // 本次启动流程内用户选择「暂时跳过」或取消勾选（未勾选「不再提示」）的组件：
    // 仅在同一次 deploy+launch 流程的多次 EnsureExtrasAsync 之间免于重复弹窗，
    // 不写盘为 failed@ 退避，下一次启动仍会按提示文案重新询问。
    private int _extrasTempSkipGeneration = -1;
    private readonly HashSet<string> _extrasTempSkippedInLaunch = new(StringComparer.OrdinalIgnoreCase);

    private static string TempExtraSkipKey(string repo, string id) => $"{repo}\0{id}";

    /// <summary>
    /// 一条 extras 的结算状态键（存在这个仓库的配置档里）：<c>skip</c> / <c>done</c> /
    /// <c>failed@&lt;秒&gt;</c>。语义全在 <see cref="RepositoryExtras"/> 里，这里只负责读写，
    /// 不认任何具体 id。
    /// </summary>
    private static string ExtraStateKey(string id) => RepositoryExtras.StateKey(id);

    private static string ExtraState(LauncherSettings settings, string repo, string id) =>
        settings.LaunchProfileFor(repo).TryGetValue(ExtraStateKey(id), out string? state)
            ? state ?? string.Empty
            : string.Empty;

    /// <summary>配置档里的任意键（记住勾选这类非单项状态用它读写）。</summary>
    private static string ProfileValue(LauncherSettings settings, string repo, string key) =>
        settings.LaunchProfileFor(repo).TryGetValue(key, out string? value) ? value ?? string.Empty : string.Empty;

    /// <summary>把「记住我的选择」连同这次的勾选一起写进仓库配置档。</summary>
    private static bool RememberExtraChoice(string repo, IReadOnlyList<PendingRepositoryExtra> selected,
        IReadOnlyList<PendingRepositoryExtra> unselected) =>
        LauncherSettingsChanges.EditExtras(repo, values =>
            RequiredExtraPolicy.MergeChoices(values, selected.Select(item => item.Extra.Id),
                unselected.Select(item => item.Extra.Id)));

    private static bool ClearRememberedExtraChoice(string repo) =>
        LauncherSettingsChanges.EditExtras(repo, values =>
        {
            values.Remove(RepositoryExtras.RememberKey);
            values.Remove(RepositoryExtras.ChosenKey);
            values.Remove(RepositoryExtras.UnchosenKey);
        });

    private static void MarkExtraState(string repo, string id, string state) =>
        MarkExtraStates(repo, [(id, state)]);

    private static void MarkExtraStates(string repo, IEnumerable<(string Id, string State)> updates)
    {
        if (!LauncherSettingsChanges.EditExtras(repo, values =>
        {
            foreach ((string id, string state) in updates)
                values[ExtraStateKey(id)] = state;
        }))
            LauncherLog.Write("launch", "未能保存组件状态，下次启动时重新检查。");
    }

    private static bool ClearExtraStates(string repo, IEnumerable<string> onlyIds) =>
        LauncherSettingsChanges.EditExtras(repo, values => RepositoryExtras.RemoveExtraStates(values, onlyIds));

    /// <summary>日志里写清楚这条 extras 走哪条路装，省得用户以为又在让端口裸连。</summary>
    private static string DescribeExtra(RepositoryExtra extra)
    {
        if (extra.Source is { IsUsable: true } source)
        {
            var urls = new List<string>();
            if (source.Files.Count > 0)
            {
                foreach (RepositoryExtraFile file in source.Files)
                    urls.Add(file.Url);
            }
            else
            {
                urls.Add(source.Url);
            }
            var shown = urls.Select(url => url.Length > 72 ? url[..72] + "…" : url);
            return $"启动器下载（{string.Join("、", shown)}）";
        }

        return extra.Command.Count > 0
            ? $"端口自己的下载命令 {string.Join(' ', extra.Command)}"
            : "契约没有可用的安装方式";
    }

    private async Task<bool> EnsureExtrasAsync(LauncherJob job, InstalledPort installed, string repo,
        RequiredExtraPolicy requiredExtras, CancellationToken token, InstalledBuild? deployment = null)
    {
        if (VersionFor(repo, installed.Version) is not { } version)
            return true;
        if (deployment is null && version.Extras.Count == 0 && !version.InvalidRequiredExtras)
            return true;
        var context = BuildContractContext(installed, version);
        var required = version.Extras.Where(item => item.Required)
            .Select(item => (Extra: item, Target: LauncherVersionContract.Expand(item.Target, context))).ToArray();
        if (version.InvalidRequiredExtras)
        {
            job.Log("必需运行库清单无效（目录解析失败），已停止本次启动", "error");
            using (EnterPreLaunchDialogScope())
                await ShowErrorDialogAsync(_text.Get("requiredExtraTitle"), _text.Get("requiredExtraInvalid"));
            return false;
        }
        if (required.Length > 0)
        {
            var validation = await RepositoryExtras.ValidateRequiredTargetsAsync(required, installed.PortDir, token);
            if (!validation.Valid)
            {
                string reasonKey = validation.Failure switch
                {
                    RepositoryExtras.RequiredTargetFailure.Link => "requiredExtraReasonLink",
                    RepositoryExtras.RequiredTargetFailure.TypeConflict => "requiredExtraReasonTypeConflict",
                    RepositoryExtras.RequiredTargetFailure.Access => "requiredExtraReasonAccess",
                    RepositoryExtras.RequiredTargetFailure.Io => "requiredExtraReasonIo",
                    _ => "requiredExtraReasonManifest",
                };
                string reason = _text.Get(reasonKey);
                var matched = required.FirstOrDefault(item => item.Extra.Id == validation.ExtraId).Extra;
                string component = matched is not null ? Localized(matched.Titles, matched.Id) : validation.ExtraId;
                string rel = validation.RelativePath.Length > 0 ? validation.RelativePath : ".";
                job.Log($"必需运行库校验失败：extra={validation.ExtraId}, reason={validation.Failure}, path={rel}", "error");
                string detail = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    _text.Get("requiredExtraInvalidDetail"), component, rel, reason);
                using (EnterPreLaunchDialogScope())
                    await ShowErrorDialogAsync(_text.Get("requiredExtraTitle"), detail);
                return false;
            }
        }
        if (installed.IsAdopted)
        {
            var missingNames = new List<string>();
            var missingKeys = new List<string>();
            foreach (var (extra, target) in required)
            {
                token.ThrowIfCancellationRequested();
                if (_closed) return false;
                var check = await RepositoryExtras.CheckRequiredFilesAsync(extra, target, token, installed.PortDir);
                token.ThrowIfCancellationRequested();
                if (!check.Installed)
                {
                    missingNames.Add(Localized(extra.Titles, extra.Id));
                    missingKeys.Add(extra.Id + "\0" + RepositoryExtras.InstalledState(extra, target));
                }
            }
            return await requiredExtras.ConfirmAdoptedAsync(repo, installed.Version, installed.PortDir, missingKeys, () =>
            {
                string list = string.Join("、", missingNames);
                job.Log($"已纳管的本地版本缺少必需运行库（{list}），为避免覆盖手动文件，不自动写入", "warn");
                return AskAdoptedMissingExtrasAsync(list, token);
            });
        }

        var resolved = LauncherVersionContract.ResolveSettings(version, context);
        var environment = LauncherVersionContract.BuildLaunchEnvironment(version, context, resolved);
        if ((deployment != null || version.Extras.Any(item => !item.Required))
            && !await EnsureOptionalExtrasAsync(job, installed, repo, version, context, resolved, environment, token, deployment))
            return false;

        // Check after optional writes. Neither a remembered opt-out nor dismissing the optional
        // picker may suppress a required check, including before starting precompilation.
        foreach (var (extra, target) in required)
        {
            token.ThrowIfCancellationRequested();
            if (_closed) return false;
            string name = Localized(extra.Titles, extra.Id);
            bool mirrorQuota = false;
            async Task<RepositoryExtraInstallOutcome> InstallAsync()
            {
                string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("requiredExtraProgress"), name);
                StartStage(caption);
                try
                {
                    SetGameLaunchLoadingStatus(caption, null);
                    using var extraTask = LauncherRuntime.UpdateCoordinator.Track("extra", name, repo, repo,
                        isUpdate: false, parent: token);
                    using var downloadScope = LauncherDownloadGate.Bind(extraTask.Id);
                    extraTask.ReportStatus(caption);
                    using var extraCts = CancellationTokenSource.CreateLinkedTokenSource(token, extraTask.Token);
                    var result = await RepositoryExtras.EnsureAsync(extra, target, Path.Combine(installed.PortDir, installed.Exe),
                        installed.PortDir, environment, (line, level) => job.Log(line, level),
                        (text, percent) => extraTask.ReportStatus(RepositoryExtras.LocalizeProgress(text, _text.Get), percent),
                        extraCts.Token, repo, installed.Version);
                    extraTask.Complete(result.Ok, result.Ok ? _text.Get("updatesDone") : result.Message);
                    mirrorQuota = result.MirrorQuota;
                    if (!result.Ok) job.Log($"必需运行库 {extra.Id} 安装失败：{result.Message}", "error");
                    return result;
                }
                finally { StopStage(); }
            }

            var status = await requiredExtras.EnsureAsync(repo, installed.Version, extra, target,
                installed.PortDir, InstallAsync, prompt => AskRequiredExtraAsync(name, prompt, token, mirrorQuota), token);
            if (_closed || status == RequiredExtraResult.Cancelled)
                return false;
            if (status == RequiredExtraResult.ContinuedOnce)
            {
                job.Log($"必需运行库 {extra.Id} 未装齐，用户选择仅本次继续", "warn");
                continue;
            }
            string state = RepositoryExtras.InstalledState(extra, target);
            if (ExtraState(LauncherRuntime.Settings, repo, extra.Id) != state)
                MarkExtraState(repo, extra.Id, state);
        }
        return true;
    }

    private async Task<bool> AskAdoptedMissingExtrasAsync(string missingList, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closed || Root.XamlRoot is not { } root)
            return false;
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string body = string.Format(CultureInfo.CurrentCulture, _text.Get("adoptedExtraMissingBody"), missingList);
        var dialog = LauncherDialog.Create(root, theme, _text.Get("adoptedExtraMissingTitle"),
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: _text.Get("requiredExtraOnce"),
            closeButtonText: _text.Get("cancel"));
        var dispatcher = DispatcherQueue;
        void Dismiss()
        {
            try { dialog.Hide(); }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        dialog.Opened += (_, _) => { if (token.IsCancellationRequested || _closed) Dismiss(); };
        using var registration = token.Register(() => dispatcher.TryEnqueue(Dismiss));
        var result = await LauncherDialog.ShowSerializedAsync(dialog, "extras");
        token.ThrowIfCancellationRequested();
        return !_closed && result == ContentDialogResult.Primary;
    }

    private async Task<RequiredExtraChoice> AskRequiredExtraAsync(string name, RequiredExtraPrompt prompt,
        CancellationToken token, bool mirrorQuota)
    {
        token.ThrowIfCancellationRequested();
        if (_closed || Root.XamlRoot is not { } root)
            return RequiredExtraChoice.Cancel;
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(_palette, _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        string body = string.Format(CultureInfo.CurrentCulture, _text.Get(prompt switch
        {
            RequiredExtraPrompt.Install => "requiredExtraInstall",
            RequiredExtraPrompt.Retry => "requiredExtraFailed",
            _ => "requiredExtraIntegrity",
        }), name);
        if (mirrorQuota)
            body += "\n\n" + LauncherConnectionText.Get(_text.Language, "quotaRefused");
        var dialog = LauncherDialog.Create(root, theme, _text.Get("requiredExtraTitle"),
            LauncherDialog.Scroll(LauncherDialog.Text(body, theme)),
            primaryButtonText: _text.Get(prompt == RequiredExtraPrompt.Install ? "updateInstall" : "themeStoreRetry"),
            secondaryButtonText: prompt == RequiredExtraPrompt.Retry ? _text.Get("requiredExtraOnce") : null,
            closeButtonText: _text.Get("cancel"));
        var dispatcher = DispatcherQueue;
        void Dismiss()
        {
            try { dialog.Hide(); }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        dialog.Opened += (_, _) => { if (token.IsCancellationRequested || _closed) Dismiss(); };
        using var registration = token.Register(() => dispatcher.TryEnqueue(Dismiss));
        var result = await LauncherDialog.ShowSerializedAsync(dialog, "extras");
        token.ThrowIfCancellationRequested();
        if (_closed) return RequiredExtraChoice.Cancel;
        return result switch
        {
            ContentDialogResult.Primary => RequiredExtraChoice.Install,
            ContentDialogResult.Secondary when prompt == RequiredExtraPrompt.Retry => RequiredExtraChoice.ContinueOnce,
            _ => RequiredExtraChoice.Cancel,
        };
    }

    private async Task<bool> EnsureOptionalExtrasAsync(LauncherJob job, InstalledPort installed, string repo,
        RepositoryVersion version, VersionContractContext context, IReadOnlyDictionary<string, string> resolved,
        IReadOnlyDictionary<string, string> contractEnvironment, CancellationToken token, InstalledBuild? deployment)
    {
        if (_extrasTempSkipGeneration != _launchFlowGeneration)
        {
            _extrasTempSkipGeneration = _launchFlowGeneration;
            _extrasTempSkippedInLaunch.Clear();
        }

        var settings = LauncherRuntime.Settings;
        string exe = Path.Combine(installed.PortDir, installed.Exe);

        var detectedDone = new List<(string Id, string State)>();
        var staleLegacySkips = new List<string>();
        var pending = new List<PendingRepositoryExtra>();
        var gpus = LauncherGpuInventory.Detect();

        foreach (RepositoryExtra extra in version.Extras)
        {
            token.ThrowIfCancellationRequested();
            if (extra.Required) continue;
            // An offline repository snapshot may still advertise the former Workshop component.
            if (extra.Id.Equals(LauncherWorkshopStore.EmotesExtra, StringComparison.OrdinalIgnoreCase)) continue;

            // 契约说这个档位用不着（dlss = off、fgType = off 之类），那就别下。
            if (extra.SettingKey.Length > 0
                && resolved.TryGetValue(extra.SettingKey, out string? current)
                && extra.SkipWhen.Any(skip => string.Equals(skip, current, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (RepositoryExtras.ShouldSkipForGpu(extra, resolved, gpus, out string gpuSkipReason))
            {
                job.Log($"可选文件 {extra.Id}：{gpuSkipReason}", "debug");
                continue;
            }

            string target = LauncherVersionContract.Expand(extra.Target, context);
            if (target.Length == 0)
            {
                job.Log($"可选文件 {extra.Id}：契约的 target 展开为空（{extra.Target}），跳过", "warn");
                continue;
            }

            string state = ExtraState(settings, repo, extra.Id);
            bool isSeedExtra = RepositoryExtras.IsPipelineSeedExtra(extra);
            if (await RepositoryExtras.IsOptionalInstalledForLaunchAsync(state, target, extra, installed.PortDir, token))
            {
                job.Log($"可选文件 {extra.Id}：已就绪（{target}）", "debug");
                if (!isSeedExtra && extra.Source is not { Files.Count: > 0 }
                    && !RepositoryExtras.IsSettledState(state, target, extra.Marker))
                    detectedDone.Add((extra.Id, RepositoryExtras.DoneState));
                continue;
            }

            // 兼容旧版：旧版点过「不再提示」会留下 extra.<id>=skip，旧版下载偶发失败会留下 failed@ 30 分钟退避；
            // 自动清掉这些历史标记，允许玩家重新点击启动时立刻重试补全必选/可选组件。
            if (RepositoryExtras.IsSkipState(state)
                || state.StartsWith("failed@", StringComparison.OrdinalIgnoreCase))
            {
                staleLegacySkips.Add(extra.Id);
                job.Log($"可选文件 {extra.Id}：已清除旧版跳过/失败退避标记，重新加入本次组件勾选清单", "info");
            }

            if (_extrasTempSkippedInLaunch.Contains(TempExtraSkipKey(repo, extra.Id)))
            {
                job.Log($"可选文件 {extra.Id}：本次启动已暂时跳过或刚尝试失败，不再重复提示", "debug");
                continue;
            }

            string extraTitle = Localized(extra.Titles, extra.Id);
            string extraBody = Localized(extra.Bodies, string.Empty);
            long extraBytes = RepositoryExtras.ExtraSizeBytes(extra);
            if (extra.Source is { } source && DownloadPackageCache.Contains(source.Sha256, source.SizeBytes))
            {
                extraBody = _text.Get("modsFromCache") + " · " + extraBody;
                extraBytes = 0;
            }
            pending.Add(new PendingRepositoryExtra(extra, target, isSeedExtra, extraTitle, extraBody, extraBytes));
        }

        if (staleLegacySkips.Count > 0)
            ClearExtraStates(repo, staleLegacySkips);
        if (detectedDone.Count > 0)
            MarkExtraStates(repo, detectedDone);

        var mods = deployment == null ? null :
            await DeploymentMods.AddChoicesAsync(deployment, _text, pending, token);
        if (pending.Count == 0)
            return true;

        if (_closed)
            return false;

        IReadOnlyList<PendingRepositoryExtra>? selectedMods = null;
        IReadOnlyList<PendingRepositoryExtra> toInstall = [];
        IReadOnlyList<PendingRepositoryExtra>? rememberSelected = null;
        IReadOnlyList<PendingRepositoryExtra>? rememberUnselected = null;
        bool rememberChoice = string.Equals(ProfileValue(settings, repo, RepositoryExtras.RememberKey), "1",
            StringComparison.OrdinalIgnoreCase);
        if (rememberChoice)
        {
            // 记住过就直接沿用上次的勾选，不再弹清单：明确勾过的装，明确取消的跳过，
            // 契约后来新增的条目按类别默认（组件装、Mod 不装）。
            HashSet<string> chosen = RepositoryExtras.ParseIdList(ProfileValue(settings, repo, RepositoryExtras.ChosenKey));
            HashSet<string> unchosen = RepositoryExtras.ParseIdList(ProfileValue(settings, repo, RepositoryExtras.UnchosenKey));
            var remembered = new List<PendingRepositoryExtra>(pending.Count);
            foreach (PendingRepositoryExtra item in pending)
            {
                bool install = chosen.Contains(item.Extra.Id)
                               || (!unchosen.Contains(item.Extra.Id) && (!item.Extra.IsMod || item.DefaultMigration));
                if (install)
                    remembered.Add(item);
                else
                    _extrasTempSkippedInLaunch.Add(TempExtraSkipKey(repo, item.Extra.Id));
            }
            toInstall = remembered;
            job.Log($"可选组件：沿用记住的勾选（装 {remembered.Count} / 跳过 {pending.Count - remembered.Count}），不再弹窗", "info");
        }
        else if (Root.XamlRoot is { } xamlRoot)
        {
            // 保持游戏载入动画与内联加载态在后台持续运行，不收起也不重建 ThemePlayback：
            // WinUI 3 WebView2 走 DirectComposition 合成，PopupRoot 里的 ContentDialog 自然浮在加载层上方。
            StartStage(TextOrFallback("extraBatchWaitingStatus", "等待选择可选组件"));

            RepositoryExtrasSelection selection;
            using (EnterPreLaunchDialogScope())
            {
                try
                {
                    var theme = LauncherDialogTheme.FromPalette(_palette,
                        _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
                    selection = await RepositoryExtrasDialog.ShowAsync(
                        xamlRoot, pending, _text, theme, DispatcherQueue, token).ConfigureAwait(true);
                }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException
                                                  or InvalidOperationException)
                {
                    if (_closed)
                        return false;
                    token.ThrowIfCancellationRequested();
                    LauncherLog.Write("extras", $"可选组件弹窗未能打开：{error.Message}");
                    job.Log($"可选组件弹窗未能打开（{error.Message}），本次暂时跳过安装", "warn");
                    foreach (PendingRepositoryExtra item in pending)
                        _extrasTempSkippedInLaunch.Add(TempExtraSkipKey(repo, item.Extra.Id));
                    return true;
                }
            }

            if (_closed)
                return false;
            token.ThrowIfCancellationRequested();

            if (selection.Action == RepositoryExtrasDialogAction.SkipAllTemporary)
            {
                foreach (PendingRepositoryExtra item in pending)
                {
                    _extrasTempSkippedInLaunch.Add(TempExtraSkipKey(repo, item.Extra.Id));
                    job.Log($"可选文件 {item.Extra.Id}：用户选择暂时跳过，本次继续启动", "info");
                }
                return true;
            }

            if (selection.Unselected.Count > 0)
            {
                foreach (PendingRepositoryExtra item in selection.Unselected)
                {
                    _extrasTempSkippedInLaunch.Add(TempExtraSkipKey(repo, item.Extra.Id));
                    job.Log($"可选文件 {item.Extra.Id}：用户取消勾选，本次跳过安装", "info");
                }
            }

            toInstall = selection.Selected;

            if (selection.RememberChoice)
            {
                rememberSelected = selection.Selected;
                rememberUnselected = selection.Unselected;
            }
        }

        if (mods != null)
        {
            var selected = toInstall;
            toInstall = selected.Where(p => p.ModId == null).ToList();
            if (selected.Any(p => p.ModId != null))
            {
                // Install repository runtimes before adding workshop files (especially SDL).
                selectedMods = selected;
            }
        }
        if (toInstall.Count == 0 && selectedMods == null)
        {
            if (rememberSelected is not null && rememberUnselected is not null)
            {
                if (RememberExtraChoice(repo, rememberSelected, rememberUnselected))
                    job.Log("可选组件：已记住这次勾选，下次启动不再询问", "info");
                else
                    job.Log("可选组件：保存记住的勾选失败，下次启动仍会询问", "warn");
            }
            return true;
        }

        if (toInstall.Count > 0)
        {
            var requiredTargets = version.Extras.Where(item => item.Required)
                .Select(item => (Extra: item, Target: LauncherVersionContract.Expand(item.Target, context)))
                .ToArray();
            var optionalFileTargets = toInstall
                .Where(item => item.Extra.Source is { Files.Count: > 0 })
                .Select(item => (Extra: item.Extra, Target: item.Target))
                .ToArray();
            if (optionalFileTargets.Length > 0
                && !await RepositoryExtras.FileTargetsValidAsync(requiredTargets, optionalFileTargets,
                    installed.PortDir, token))
            {
                job.Log("可选文件目标与必需文件目标冲突，已停止安装以避免覆盖文件", "error");
                if (rememberChoice)
                {
                    bool cleared = ClearRememberedExtraChoice(repo);
                    job.Log(cleared
                        ? "已清除这组记住的勾选，下次启动会重新询问可选组件"
                        : "当前会话已清除这组记住的勾选，但无法保存清除结果；请在设置里恢复询问后重试",
                        "warn");
                }
                return false;
            }
        }

        if (rememberSelected is not null && rememberUnselected is not null)
        {
            if (RememberExtraChoice(repo, rememberSelected, rememberUnselected))
                job.Log("可选组件：已记住这次勾选，下次启动不再询问", "info");
            else
                job.Log("可选组件：保存记住的勾选失败，下次启动仍会询问", "warn");
        }

        using var unifiedBatch = BeginUnifiedDownloadBatch();
        var coordinator = LauncherRuntime.UpdateCoordinator;

        // Show queued components before they acquire a download slot.
        var queuedExtras = new List<(PendingRepositoryExtra Item, string Title, LauncherUpdateCoordinator.UpdateTaskHandle TaskHandle)>(toInstall.Count);
        foreach (var item in toInstall)
        {
            string extraTitle = Localized(item.Extra.Titles, item.Extra.Id);
            var handle = coordinator.Track("extra", extraTitle, repo, repo, isUpdate: false, parent: token);
            handle.ReportQueued(_text.Get("updatesQueued"));
            queuedExtras.Add((item, extraTitle, handle));
        }

        string? lastFailureHint = null;
        string? quotaHint = null;

        var extraTasks = queuedExtras.Select(async entry =>
        {
            var (item, extraTitle, extraTask) = entry;
            RepositoryExtra extra = item.Extra;
            string target = item.Target;
            using var extraHandleScope = extraTask;
            using var downloadScope = LauncherDownloadGate.Bind(extraTask.Id);
            using var extraCts = CancellationTokenSource.CreateLinkedTokenSource(token, extraTask.Token);
            IDisposable? slot = null;
            try
            {
                slot = await coordinator.AcquireSlotAsync(extraCts.Token).ConfigureAwait(true);
                extraCts.Token.ThrowIfCancellationRequested();
                job.Log($"可选文件 {extra.Id}：开始安装到 {target} —— {DescribeExtra(extra)}");
                extraTask.ReportStatus(_text.Get("workshopDownloading"));

                var outcome = extra.Source is { Files.Count: > 0 } && !ClearExtraStates(repo, [extra.Id])
                    ? new RepositoryExtraInstallOutcome(false, "无法清除旧的组件安装记录")
                    : await RepositoryExtras.EnsureAsync(extra, target, exe, installed.PortDir,
                        contractEnvironment,
                        (line, level) => job.Log(line, level),
                        (text, percent) =>
                        {
                            string localized = RepositoryExtras.LocalizeProgress(text, _text.Get);
                            extraTask.ReportStatus(localized, percent);
                        },
                        extraCts.Token, repo, installed.Version).ConfigureAwait(true);

                extraTask.Complete(outcome.Ok,
                    outcome.Ok ? _text.Get("updatesDone")
                    : extraTask.Token.IsCancellationRequested ? _text.Get("consoleStateCancelled")
                    : outcome.Message);

                if (outcome.Ok)
                {
                    MarkExtraState(repo, extra.Id, RepositoryExtras.InstalledState(extra, target));
                    job.Log($"可选文件 {extra.Id}：装好了 —— {outcome.Message}");
                    return;
                }

                if (extraTask.Token.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    job.Log($"可选文件 {extra.Id}：已单独取消", "warn");
                    return;
                }

                token.ThrowIfCancellationRequested();
                _extrasTempSkippedInLaunch.Add(TempExtraSkipKey(repo, extra.Id));
                job.Log($"可选文件 {extra.Id}：安装失败 —— {outcome.Message}", "error");
                if (outcome.MirrorQuota)
                {
                    Interlocked.CompareExchange(ref quotaHint, LauncherConnectionText.Get(_text.Language, "quotaRefused"), null);
                    return;
                }
                string hint = outcome.NeedsProxy
                    ? string.Format(CultureInfo.CurrentCulture, _text.Get("extraInstallNoProxyFormat"), extra.Id)
                    : string.Format(CultureInfo.CurrentCulture, _text.Get("extraInstallFailedFormat"), extra.Id);
                Interlocked.CompareExchange(ref lastFailureHint, hint, null);
            }
            catch (OperationCanceledException) when (extraTask.Token.IsCancellationRequested && !token.IsCancellationRequested)
            {
                extraTask.Cancelled(_text.Get("consoleStateCancelled"));
                job.Log($"可选文件 {extra.Id}：已单独取消", "warn");
            }
            finally
            {
                slot?.Dispose();
            }
        }).ToArray();

        await Task.WhenAll(extraTasks).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        if (quotaHint is not null) SetLaunchHint(quotaHint);
        else if (lastFailureHint is not null) SetLaunchHint(lastFailureHint);

        if (mods != null && selectedMods != null)
        {
            try
            {
                var warnings = await mods.ApplyAsync(selectedMods, message =>
                {
                    StartStage(message);
                    SetGameLaunchLoadingStatus(message, null);
                    job.Log(message);
                }, token);
                if (warnings != null && !_closed)
                {
                    job.Log(warnings, "warn");
                    using (EnterPreLaunchDialogScope()) await ShowErrorDialogAsync(_text.Get("settingsWorkshop"), warnings);
                }
            }
            finally
            {
                StopStage();
                ReportModTransfers(job, repo, mods.Transfers);
            }
        }
        StopStage();
        return true;
    }

    /// <summary>四语文案：按当前语言，退回简中，再退回给定兜底。</summary>
    private string Localized(IReadOnlyDictionary<string, string> map, string fallback)
    {
        foreach (string key in new[] { _text.Language, "zh-CN", "en", "ja", "zh-Hant", "zh-TW" })
        {
            if (map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        }
        return fallback;
    }

    private string TextOrFallback(string key, string fallback)
    {
        string value = _text.Get(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    /// <summary>
    /// 存档冲突 / 来源缺失时允许用户显式跳过本次待同步请求并直接启动（不覆盖任何现有存档），
    /// 避免待同步状态卡死后无法进入游戏。
    /// </summary>
    private async Task<bool> HandleRecoverableSaveFailureAsync(LauncherJob job, LauncherSettings settings, string repo,
        string detail, CancellationToken token)
    {
        string title = _text.Get("launchFailedTitle");
        LauncherLog.Write("launch",
            $"失败：{title} —— {detail.Replace("\r", string.Empty).Replace("\n", " / ")}");
        await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
        if (_closed || Root.XamlRoot is not { } xamlRoot)
        {
            SetLaunchHint(null);
            UpdateLaunchAvailability();
            return false;
        }

        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(),
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        LauncherVI.Ai.AiErrorContext? askAiContext = null;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(LauncherDialog.Scroll(LauncherDialog.Text(detail, theme, monospace: true)));
        var askAiButton = AskAiButton.ForDialog(_text, theme, _reduceMotion);
        content.Children.Add(askAiButton);

        string skipLabel = _text.Get("launchSaveSkipSyncAction");
        if (string.IsNullOrWhiteSpace(skipLabel) || string.Equals(skipLabel, "launchSaveSkipSyncAction", StringComparison.Ordinal))
            skipLabel = "跳过同步并直接启动";

        var dialog = LauncherDialog.Create(xamlRoot, theme, title, content,
            primaryButtonText: skipLabel,
            secondaryButtonText: _text.Get("errorDialogCopy"),
            closeButtonText: _text.Get("errorDialogClose"),
            defaultButton: ContentDialogButton.Close);
        askAiButton.Click += (_, _) =>
        {
            askAiContext = new LauncherVI.Ai.AiErrorContext(
                Title: title,
                Summary: detail,
                Stage: "launcher_error",
                RepoId: repo);
            dialog.Hide();
        };
        AttachDialogBackSound(dialog);

        ContentDialogResult answer = ContentDialogResult.None;
        _errorDialogOpen = true;
        try
        {
            answer = await LauncherDialog.ShowSerializedAsync(dialog, "ui");
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("ui", $"存档失败弹窗异常：{error.Message}");
        }
        finally
        {
            _errorDialogOpen = false;
        }

        if (askAiContext is not null)
        {
            SetLaunchHint(null);
            UpdateLaunchAvailability();
            _ = AiChatDrawer.OpenWithErrorContextAsync(askAiContext, LaunchButton, _reduceMotion);
            return false;
        }

        if (answer == ContentDialogResult.Primary && !_closed && !token.IsCancellationRequested)
        {
            bool cleared = LauncherSaves.ClearPendingSlot(settings, repo, () => LauncherSettingsStore.Save(settings));
            job.Log(cleared
                ? "用户已跳过冲突的待同步存档并直接启动游戏（未覆盖任何存档文件）"
                : "用户选择跳过本次待同步存档直接启动（设置保存未完成，已按当前存档继续）", "warn");
            await BeginGameLaunchLoadingAsync().ConfigureAwait(true);
            StartStage(_text.Get("launchStarting"));
            return true;
        }

        if (answer == ContentDialogResult.Secondary)
            CopyToClipboard($"{title}\n{detail}");
        SetLaunchHint(null);
        UpdateLaunchAvailability();
        LaunchButton.Focus(FocusState.Keyboard);
        return false;
    }

    /// <summary>失败收尾：先收回加载动画，再弹应用内错误框（复制 / 关闭），最后回到默认按钮状态。</summary>
    private async Task FailAsync(string title, string detail, (string Repo, string Version)? publicDownload404 = null)
    {
        // 失败必须落盘（issue #39 建议 5 / #43 建议 5）：预编译退出、缓存不可写、启动计划缺失
        // 这些以前只活在弹窗里，用户把窗口一关就什么都不剩。日志写不进去时
        // LauncherLog 会把状态挂在 WriteBroken 上，界面照样会提示（ComposeLaunchStatus）。
        LauncherLog.Write("launch",
            $"失败：{title} —— {detail.Replace("\r", string.Empty).Replace("\n", " / ")}");
        await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
        SetLaunchHint(null);
        UpdateLaunchAvailability();
        if (!_closed)
            await ShowErrorDialogAsync(title, detail, publicDownload404: publicDownload404).ConfigureAwait(true);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int nCmdShow);

    private const int SwShowMinNoActive = 7;
    private const int SwRestore = 9;

    /// <summary>游戏窗口拉起后自动将启动器最小化到任务栏，把前台和渲染资源让给游戏。</summary>
    private void MinimizeToTaskbarForGame()
    {
        if (_closed || !AppWindow.IsVisible)
            return;

        // 延后到 Low 优先级再用 Win32 ShowWindow(SW_SHOWMINNOACTIVE) 最小化：
        // 避免在 ReturnFromLaunchLoadingAsync 刚切焦点/收加载页的同一帧里调用
        // OverlappedPresenter.Minimize() 触发 WinUI CoreMessagingXP 0xC000027B (E_INVALIDARG) 崩溃，
        // 同时不抢占刚拉起的游戏前台焦点。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closed || !AppWindow.IsVisible || !LauncherProcess.IsRunningNoPump(_gameProcess))
                return;
            try
            {
                nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
                if (hwnd == 0 || IsIconic(hwnd))
                    return;
                _minimizedForGame = true;
                ShowWindow(hwnd, SwShowMinNoActive);
                LauncherLog.Write("launch", "游戏已启动，启动器自动最小化到任务栏");
            }
            catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                _minimizedForGame = false;
                LauncherLog.Write("launch", $"自动最小化到任务栏失败（已忽略）：{error.Message}");
            }
        });
    }

    /// <summary>游戏退出后把因游戏启动而最小化的启动器窗口从任务栏恢复回来。</summary>
    private void RestoreFromGameMinimize()
    {
        bool shouldRestore = _minimizedForGame;
        _minimizedForGame = false;
        if (!shouldRestore || _closed || !AppWindow.IsVisible)
            return;
        try
        {
            nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            if (hwnd != 0 && IsIconic(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
                Activate();
                LauncherLog.Write("launch", "游戏已退出，启动器从任务栏恢复");
            }
        }
        catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            LauncherLog.Write("launch", $"从任务栏恢复窗口失败（已忽略）：{error.Message}");
        }
    }

    /// <summary>Wait for the game to exit, then explain the exit code when it is not 0.</summary>
    private async Task WatchGameExitAsync(LaunchSessions.Attempt attempt, LaunchPlan? plan, string repo,
        LauncherLarpLaunch.Output? larpOutput = null, GpuAdapter? larpGpu = null, bool larpRetried = false,
        TaskCompletionSource<GameRunExitOutcome>? benchmarkExitTcs = null,
        FallbackFpsCollector? benchmarkFpsObserver = null, bool exitedBeforeWindow = false, string? runVersion = null,
        RepositoryVersion? runContract = null, string? runPortDir = null,
        Task<KnownGoodRun?>? recoveryCapture = null)
    {
        if (!attempt.TryWatch()) return;
        var process = attempt.Process!;
        bool forceStopped = false;
        bool wasCurrent = false;
        int code = 0;
        bool outcomeReported = false;
        bool exitCodeKnown = false;
        double? processSeconds = null;
        DateTimeOffset? processExitedAt = null;
        Task reportWrite = Task.CompletedTask;
        runVersion ??= LauncherRuntime.InstalledFor(repo)?.Version;
        LauncherNativeFault? nativeExit = null;
        bool knownStart = true;
        // 标题自己写的转储只有「本次运行之后」的才算数，先把起点记下来。
        DateTime startedUtc;
        try
        {
            startedUtc = process.StartTime.ToUniversalTime();
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            knownStart = false;
            startedUtc = DateTime.UtcNow.AddMinutes(-30);
        }
        try
        {
            try
            {
                await LauncherProcess.WaitForExitOffThreadAsync(process, _lifetime.Token);
                // Read the exit code before disposing: Process throws
                // "No process is associated with this object" once it has been disposed.
                code = process.ExitCode;
                exitCodeKnown = true;
                if (knownStart)
                {
                    // ExitTime avoids counting UI delay and the transition out of the loading screen.
                    try
                    {
                        DateTime exitedUtc = process.ExitTime.ToUniversalTime();
                        processExitedAt = new DateTimeOffset(exitedUtc);
                        processSeconds = Math.Max(0, (exitedUtc - startedUtc).TotalSeconds);
                        // A custom executable's filename may itself contain private information.
                        if (code != 0 && repo != CustomRepositoryId && plan is not null)
                            nativeExit = new LauncherNativeFault(process.Id, startedUtc, exitedUtc, code,
                                Path.GetFileName(plan.Exe));
                    }
                    catch (Exception error) when (error is InvalidOperationException or NotSupportedException
                        or System.ComponentModel.Win32Exception) { }
                }
            }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
            {
                return;
            }
            finally
            {
                forceStopped = attempt.Forced;
                try
                {
                    if (exitCodeKnown)
                    {
                        // ReleaseGameProcess may close the launcher on a deferred quit.
                        // Start both writes before releasing the process. The crash
                        // dialog also allows a short grace period for the history.
                        if (forceStopped || code == 0)
                        {
                            benchmarkExitTcs?.TrySetResult(new GameRunExitOutcome(code, forceStopped, string.Empty));
                            outcomeReported = true;
                        }
                        reportWrite = RecordPersonalRun(attempt, repo, runVersion, code, processSeconds, processExitedAt,
                            forceStopped, exitedBeforeWindow, plan);
                        Task snapshot = CompleteRecoveryAsync(recoveryCapture, code, processSeconds,
                            forceStopped, attempt.Settings.SafeMode);
                        if (_deferredExit.Pending && !Environment.HasShutdownStarted)
                            await Task.WhenAny(Task.WhenAll(reportWrite, snapshot, attempt.LocalMetrics), Task.Delay(1000));
                    }
                }
                finally
                {
                    wasCurrent = attempt.CanHandleExit;
                    ReleaseGameProcess(attempt, exitCodeKnown ? code : null, processSeconds);
                }
            }

            if (!wasCurrent) return;

            // Recovery launches skip the normal window wait. Mark the original build
            // even if an exit request was deferred until this run finished.
            if (!forceStopped && code == 0 && runPortDir != null && !exitedBeforeWindow)
                LauncherSettingsStore.RecordLaunchedDirectory(repo, runPortDir);

            if (_closed || _exitRequested)
                return;

            if (forceStopped)
            {
                SetLaunchHint(_text.Get("launchForceStopped"));
                if (_gameProcess is null) RestoreFromGameMinimize();
                return;
            }

            var diagnosis = LauncherLaunch.DescribeExitCode(code);
            if (code == 0)
            {
                SetLaunchHint(null);
                RestoreFromGameMinimize();
                return;
            }

            // Normal gameplay crashes use the existing game report. Classify only nonzero
            // exits before the first window or within the same two-second custom-port grace period.
            bool startupExit = LaunchExitPolicy.IsStartupFailure(code, processSeconds, exitedBeforeWindow,
                forceStopped, benchmarkFpsObserver?.EnteredWorld);
            void ReportStartupExit(string? detail)
            {
                if (startupExit && !_closed && !_lifetime.IsCancellationRequested)
                    ReportLaunchFailure("launch-early-exit", detail, exitCode: code, repo: repo,
                        operation: repo == CustomRepositoryId ? "Custom" : exitedBeforeWindow ? "BeforeWindow" : "EarlyExit",
                        elapsedSeconds: processSeconds, nativeExit: nativeExit, runVersion: runVersion);
            }

            if (plan is null)
            {
                string summary = $"0x{code:X8}";
                benchmarkExitTcs?.TrySetResult(new GameRunExitOutcome(
                    code,
                    false,
                    BuildTelemetryCrashSummary(code, LauncherLarpLaunch.Failure.None, null, null, null, null, benchmarkFpsObserver?.DetectedErrorSummary)));
                outcomeReported = true;
                ReportStartupExit(benchmarkFpsObserver?.DetectedErrorSummary);
                string report = BuildCrashDiagnosticReport(repo, code, summary, null);
                SetLaunchHint(null);
                RestoreFromGameMinimize();
                await ShowErrorDialogAsync(_text.Get("launchExitTitle"), summary, report);
                return;
            }

            var larpFailures = larpOutput?.Failures ?? LauncherLarpLaunch.Failure.None;
            void CompleteCrashOutcome(string? exception = null, string? victoryError = null, string? portReport = null)
            {
                if (outcomeReported) return;
                benchmarkExitTcs?.TrySetResult(new GameRunExitOutcome(
                    code,
                    false,
                    BuildTelemetryCrashSummary(code, larpFailures, larpOutput?.LastPipelineHash,
                        exception, victoryError, portReport, benchmarkFpsObserver?.DetectedErrorSummary)));
                outcomeReported = true;
            }

            // Complete the original run before retry plugins can outlast the sampler's wait.
            // A failed relaunch still falls through to the original crash dialog.
            if (startupExit && _gameProcess is null && !_lifetime.IsCancellationRequested)
            {
                if (larpOutput is not null &&
                    LauncherLarpLaunch.RecoveryPlan(plan, larpGpu, code, larpFailures, larpRetried) is { } recovery)
                {
                    CompleteCrashOutcome();
                    if (await TryRestartLarpAsync(recovery, repo, larpGpu, runPortDir, runVersion, runContract))
                        return;
                }
                else if (!LauncherLarpLaunch.IsPackage(plan.Exe) && LauncherRuntime.AdapterFor(repo) is { } adapter
                    && ShouldRetryWithSeriesS(code, plan, adapter, repo))
                {
                    CompleteCrashOutcome();
                    await RetryWithSeriesSAsync(plan, adapter, repo, runPortDir, runVersion, runContract);
                    return;
                }
            }

            RestoreFromGameMinimize();

            var evidence = LauncherLaunch.ScanVictoryLog(startedUtc.ToLocalTime(), plan.Workdir);
            // 端口已经把话说清楚时别再让用户猜错误码：日志里常有「哪个文件坏了」「崩在镜像哪个偏移」。
            // 只认本次进程启动之后写下的记录 —— 早于 startedUtc 的是上一次运行留下的，
            // 拿它当本次证据会把旧崩溃的偏移安到新崩溃上。
            var portLog = LauncherPortLog.Scan(startedUtc);
            // 端口自己写的崩溃日志（victory 系在端口目录、larp 在数据目录），与上面那条日志扫描互补。
            var gameCrash = LauncherLaunch.ScanGameCrashLog(plan, startedUtc.ToLocalTime());
            CompleteCrashOutcome(gameCrash?.Exception, evidence?.Error, portLog?.Report);
            string hint = unchecked((uint)code) switch
            {
                1 => _text.Get("launchExitGeneral"),
                2 => _text.Get("launchExitArguments"),
                78 => _text.Get("launchExitCapabilities"),
                0x887A0004 => _text.Get("launchExitDxgiUnsupported"),
                _ => diagnosis.Hint
            };
            string detail = code is 1 or 2 or 78 ? $"0x{code:X8}" : $"{diagnosis.Title} (0x{code:X8})";
            string reason = hint.Length > 0 ? hint : diagnosis.Title;
            if (hint.Length > 0)
                detail += $"\n{hint}";
            if (code == unchecked((int)0xC0000135) && runContract != null && runPortDir != null)
            {
                // Use the version actually started. An observed missing file is a lead,
                // not proof that it was the particular DLL the loader requested.
                string? key = await RuntimeEvidenceAsync(runContract, runPortDir, _lifetime.Token);
                if (_closed) return;
                if (key is "repoCheckRuntimeMissing" or "repoCheckRuntimeFailed")
                    reason = _text.Get(key == "repoCheckRuntimeFailed" ? "launchRuntimeCheckFailed" : key);
                if (key != null) detail += $"\n{_text.Get(key)}";
            }
            if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.DriverCapability))
            {
                reason = _text.Get("launchLarpDriverCapability");
                if (larpGpu is { DriverVersion.Length: > 0 })
                    detail += $"\n{larpGpu.Name} · {larpGpu.DriverVersion}";
            }
            else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.CommitExhausted))
                reason = _text.Get("launchLarpCommitExhausted");
            else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.OutOfMemory))
                reason = _text.Get("launchLarpOutOfMemory");
            else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.DeviceLost))
                reason = _text.Get("launchLarpDeviceLost");
            if (larpFailures != LauncherLarpLaunch.Failure.None)
                detail += $"\n{reason}";
            if (larpOutput is { LastPipelineHash.Length: > 0 })
                detail += $"\n崩溃管线: {larpOutput.LastPipelineHash}";
            if (portLog is { Report.Length: > 0 } crash)
                detail += $"\n{crash.Report}";
            // 标题（Breakpad）崩之前会自己写转储，就落在端口的临时目录里；抄出来才好交给端口作者。
            var titleDumps = await Task.Run(() => LauncherTitleDumps.Collect(startedUtc, LauncherPaths.DataDir, LauncherPaths.LogDir)).ConfigureAwait(true);
            if (titleDumps is { } dumps)
                detail += $"\n{dumps.Report}";
            ScheduleAutoCleanCrashDumps("crash-collect");
            if (evidence is { Error.Length: > 0 } found)
                detail += $"\n{found.Name}: {found.Error}";
            // 变量名别叫 crash：上面端口日志那一块已经用过这个模式变量名。
            if (gameCrash is { File.Length: > 0 } crashed)
            {
                if (crashed.Exception.Length > 0)
                    detail += $"\n{crashed.Name}: {crashed.Exception}";
                if (crashed.Frame.Length > 0 && !crashed.Exception.Contains(crashed.Frame, StringComparison.Ordinal))
                    detail += $"\n栈顶: {crashed.Frame}";
                detail += $"\n崩溃日志: {crashed.File}";
                LauncherLog.Write("launch",
                    $"游戏崩溃证据：{crashed.File}（{crashed.Exception}）");
            }
            ReportStartupExit(gameCrash?.Exception ?? evidence?.Error ?? portLog?.Report ??
                benchmarkFpsObserver?.DetectedErrorSummary ?? detail);
            if (plan.Notes.Count > 0)
                detail += "\n" + string.Join("\n", plan.Notes);

            var rdna4Kind = LauncherLarpLaunch.DiagnoseRdna4Crash(
                repo, plan.Exe, code, larpFailures, detail, plan.Env, startupExit);
            Rdna4UpscalerCrashFix? rdna4Fix = null;
            if (rdna4Kind == LauncherLarpLaunch.Rdna4CrashKind.UpscalerInitBreakpoint)
            {
                reason = _text.Get("rdna4UpscalerCrashReason");
                detail += $"\n{reason}";
                var crashProfile = LauncherPortProfiles.ResolveForRepo(repo, portDir: LauncherRuntime.InstalledFor(repo)?.PortDir);
                rdna4Fix = new Rdna4UpscalerCrashFix(repo, crashProfile);
            }
            else if (rdna4Kind == LauncherLarpLaunch.Rdna4CrashKind.MiniXsDriverInternalError)
            {
                reason = _text.Get("rdna4MiniXsCrashReason");
                detail += $"\n{reason}";
            }

            string diagnosticReport = BuildCrashDiagnosticReport(repo, code, detail, plan);
            // 进程已经退出了，副标题别再挂着「游戏运行中」。
            SetLaunchHint(null);
            // 崩溃弹窗只给三行 + 三个按钮，完整证据走「复制错误报告」；
            // 若为 0x887A0005/0x887A0006 设备重置且当前端口尚未应用 NVIDIA 着色器缓存配置，附带一键提权修复条。
            NvidiaProfileCrashFix? nvFix = null;
            if (LauncherNvidiaProfile.IsDeviceRemovedCrash(code, larpFailures, detail)
                && LauncherNvidiaProfile.IsCandidatePort(repo, plan.Exe))
            {
                try
                {
                    var nvProbe = await LauncherNvidiaProfile.ProbeAsync(repo, plan.Exe, plan.Workdir, adapters: null, _lifetime.Token)
                        .ConfigureAwait(true);
                    if (nvProbe.Status == NvidiaProfileStatus.NeedsApply)
                        nvFix = new NvidiaProfileCrashFix(repo, plan.Exe, plan.Workdir, nvProbe.Protocol, nvProbe.TargetMiB);
                }
                catch (OperationCanceledException) { }
            }
            // Defer Event 1000 lookup until an authorized check matches this exact process exit.
            if (nativeExit is { } identity)
                LauncherVI.Mcp.McpRunEvidence.RememberNative(repo, runVersion, new DateTimeOffset(identity.ExitedUtc), code,
                    async token =>
                    {
                        var reading = await identity.InspectAsync(token).ConfigureAwait(false);
                        return new LauncherVI.Mcp.McpRunEvidence.NativeReading(reading.Status,
                            reading.Fault?.Module, reading.Fault?.Offset);
                    },
                    processId: identity.ProcessId);
            if (!reportWrite.IsCompleted)
            {
                await Task.WhenAny(reportWrite, Task.Delay(250, _lifetime.Token));
                if (_closed || _exitRequested || _lifetime.IsCancellationRequested) return;
            }
            await ShowGameCrashDialogAsync(reason, code, diagnosticReport,
                nvidiaProfileFix: nvFix, rdna4UpscalerFix: rdna4Fix,
                runRepo: repo, runVersion: runVersion, runtimeSeconds: processSeconds,
                occurredAt: processExitedAt, dialogEvidence: processExitedAt is null ? null :
                    LauncherVI.Ai.AiDialogEvidence.FromExit(code, gameCrash?.Exception, gameCrash?.Frame,
                        portLog?.Report, evidence?.RefusedMb ?? 0)).ConfigureAwait(true);
        }
        finally
        {
            if (!outcomeReported)
            {
                benchmarkExitTcs?.TrySetResult(new GameRunExitOutcome(
                    exitCodeKnown ? code : null,
                    forceStopped,
                    !forceStopped && code != 0
                        ? BuildTelemetryCrashSummary(code, larpOutput?.Failures ?? LauncherLarpLaunch.Failure.None, larpOutput?.LastPipelineHash, null, null, null, benchmarkFpsObserver?.DetectedErrorSummary)
                        : string.Empty));
            }
        }
    }

    private static string BuildTelemetryCrashSummary(
        int exitCode,
        LauncherLarpLaunch.Failure larpFailures,
        string? lastPipelineHash,
        string? gameCrashException,
        string? victoryError,
        string? portLogReport,
        string? observedErrorLine)
    {
        var parts = new List<string>(2);
        if (larpFailures != LauncherLarpLaunch.Failure.None)
        {
            if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.DriverCapability)) parts.Add("Larp:DriverCapability");
            else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.CommitExhausted)) parts.Add("Larp:CommitExhausted");
            else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.OutOfMemory)) parts.Add("Larp:OutOfMemory");
            else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.DeviceLost)) parts.Add("Larp:DeviceLost");
            if (!string.IsNullOrWhiteSpace(lastPipelineHash))
                parts.Add($"pipeline={lastPipelineHash.Trim()}");
        }

        string? primary = FirstNonEmptyLine(gameCrashException)
            ?? FirstNonEmptyLine(victoryError)
            ?? FirstNonEmptyLine(portLogReport)
            ?? FirstNonEmptyLine(observedErrorLine);
        if (!string.IsNullOrWhiteSpace(primary))
            parts.Add(primary);

        if (parts.Count == 0)
            return $"Process exited with code 0x{exitCode:X8} ({exitCode})";

        return LauncherBenchmarkCollector.SanitizeErrorSummary(string.Join(" | ", parts));
    }

    private static string? FirstNonEmptyLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }
        return null;
    }

    private static string BuildCrashDiagnosticReport(string repo, int exitCode, string summary, LaunchPlan? plan)
    {
        var recentLines = LauncherLog.ReadSessions(50, 24576).Current.Lines;
        string gpuSummary = LauncherGpuInventory.DescribeDetailed(LauncherGpuInventory.Detect());
        string portVersion = LauncherRuntime.InstalledFor(repo)?.Version ?? string.Empty;
        return LauncherDiagnostics.BuildCrashReport(
            LauncherBuildInfo.DisplayVersion,
            repo,
            portVersion,
            exitCode,
            summary,
            plan?.Exe,
            plan?.Args,
            plan?.Env,
            plan?.Notes,
            gpuSummary,
            recentLines,
            LauncherRuntime.Settings.GameDir);
    }

    /// <summary>取消部署或预编译。游戏已启动时先请求正常关闭，再由用户决定是否强停。</summary>
    private void ForceStopCurrentLaunch()
    {
        if (_closed || _exitRequested)
            return;
        bool hadPending = _launchInFlight || _inlineLaunchLoading || _launchLoadingScreenOpen;
        bool hadProcess = LauncherProcess.IsRunningNoPump(_gameProcess);
        if (!hadPending && !hadProcess)
            return;

        PlayThemeSound("back");
        Process? target = hadProcess && !CancellingDeployment ? _gameProcess : null;
        if (target is not null)
        {
            switch (_closeRequests.ActionFor(target, Environment.TickCount64))
            {
                case GameSettingsSession.StopAction.Close:
                    RequestGameClose(target);
                    return;
                case GameSettingsSession.StopAction.Wait:
                    SetLaunchHint(WaitingForGameExit);
                    return;
            }
        }
        _forceStoppedByUser = target is not null;
        // The watcher owns the terminal notification even if Kill fails or exit is delayed.
        CancelLaunchPreparation();
        if (target is not null)
            KillTrackedPortProcesses(target, "强行停止");
        if (hadPending)
        {
            _ = ReturnFromLaunchLoadingAsync();
        }
        else
        {
            UpdateLaunchAvailability();
        }
        UpdateForceStopButton();
    }

    /// <summary>根据启动状态与跟踪进程是否存活，决定是否在主按钮槽位内显示「强行停止」。</summary>
    private void UpdateForceStopButton()
    {
        if (ForceStopButton is null)
            return;

        UpdateGameStopLabel();
        bool show = !_closed && (_launchInFlight || _inlineLaunchLoading || LauncherProcess.IsRunningNoPump(_gameProcess));
        var target = show ? Visibility.Visible : Visibility.Collapsed;
        if (ForceStopButton.Visibility == target)
            return;

        _forceStopStoryboard?.Stop();
        _forceStopStoryboard = null;
        bool hadFocus = !show && ForceStopButton.FocusState != FocusState.Unfocused;
        ForceStopButton.Visibility = target;
        ForceStopButton.IsEnabled = show;
        if (show)
        {
            if (_reduceMotion)
            {
                ForceStopButton.Opacity = 1;
            }
            else
            {
                ForceStopButton.Opacity = 0;
                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(180),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(fade, ForceStopButton);
                Storyboard.SetTargetProperty(fade, "Opacity");
                var storyboard = new Storyboard();
                storyboard.Children.Add(fade);
                storyboard.Completed += (_, _) =>
                {
                    // 只有"自己还是当前动画"时才把透明度钉到 1：隐藏/重开时旧动画的
                    // Completed 也可能晚一步到达，否则会把新一次的显示状态改掉。
                    if (ReferenceEquals(_forceStopStoryboard, storyboard))
                        ForceStopButton.Opacity = 1;
                };
                _forceStopStoryboard = storyboard;
                storyboard.Begin();
            }
            DispatcherQueue.TryEnqueue(UpdateFocusTargets);
        }
        else
        {
            ForceStopButton.Opacity = 1;
            if (hadFocus && !PreferencesPane.IsOpen && LaunchButton.IsEnabled)
                LaunchButton.Focus(FocusState.Programmatic);
            UpdateFocusTargets();
        }
    }

    // Only preparation jobs own cancellable child tools. A running game is never
    // attached to this job and may be killed only by the explicit Force action.
    private void CancelLaunchPreparation()
    {
        _launchCancellation?.Cancel();
        _launchJob?.Cancel();
    }

    private void KillTrackedPortProcesses(Process process, string reason)
    {
        try
        {
            if (!ReferenceEquals(process, _gameProcess) || !LauncherProcess.IsRunningNoPump(process))
                return;
            LauncherLog.Write("launch", $"{reason}：结束端口进程树（pid {process.Id}）");
            Sessions.Active!.Forced = true;
            process.Kill(entireProcessTree: true);
            // Do not dispose or forget a process until its watcher observes the exit.
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException or AggregateException)
        {
            if (LauncherProcess.IsRunningNoPump(process))
            {
                if (Sessions.Active is { } active && active.Process == process) active.Forced = false;
                if (!_closed) SetLaunchHint(GameText("游戏仍在运行，请重试", "遊戲仍在執行，請重試",
                    "The game is still running. Try again.", "ゲームはまだ実行中です。もう一度お試しください。"));
            }
            LauncherLog.Write("launch", $"{reason}：结束端口进程失败：{error.Message}");
        }
    }

    private static string? RepositoryInstallAction(InstalledPort? installed, string wanted) =>
        installed is null ? "launchDeployNow" :
        wanted.Length > 0 && !LauncherRepositoryInstall.Same(installed.Version, wanted) ? "launchSwitchVersion" : null;

    // ShadersReady also returns true for repositories that never need precompilation.
    // Only a supported contract or an adapter fallback can warrant a lightning icon.
    private static bool SupportsLaunchPrecompile(RepositoryVersion? contract, LauncherAdapter? adapter,
        LauncherSettings settings, string repo, string version) =>
        contract is { IsLauncherCompatible: true, ShaderCache: { Supported: true, Precompile: not null } } ||
        (contract?.AllowsAdapterPrecompile != false && !settings.IsPrecompileUnsupported(repo, version)
            && adapter is not null && LauncherPrecompile.Support(adapter).Supported);

    private bool LaunchButtonNeedsGameDirectory()
    {
        if (LauncherRuntime.HasGameDirectory)
            return false;

        var settings = LauncherRuntime.Settings;
        string? repo = SelectedRepository;
        if (repo is null)
            return true;
        if (repo == CustomRepositoryId)
        {
            // An explicit custom command may be independent of the Xbox title.
            // Standalone LMB's generated run command always needs the game executable.
            string exe = settings.Ui.CustomRepositoryExecutable;
            return LauncherLocalRepository.NormalizeArguments(settings.Ui.CustomRepositoryArguments).Length == 0
                && IsCustomExecutable(exe) && LauncherLocalRepository.IsStandaloneLmb(exe);
        }

        var installed = LauncherRuntime.InstalledFor(repo);
        string wanted = RepositoryPickerPanel.SelectedVersion;
        bool hasDeployRoot = !string.IsNullOrWhiteSpace(settings.EffectivePortsDir);
        if (RepositoryInstallAction(installed, wanted) is not null)
        {
            // 未配游戏目录但用户已显式配置了「仓库位置」时，允许先部署/切换版本，不提前卡死。
            return !hasDeployRoot;
        }

        string version = wanted.Length > 0 ? wanted : installed?.Version ?? string.Empty;
        bool? needsGame = ContractNeedsGamePath(repo, version, LauncherRuntime.AdapterFor(repo));
        return needsGame != false;
    }

    private void SetLaunchSymbol(string? glyph)
    {
        LaunchGlyph.Glyph = glyph ?? LaunchProgressPresentation.LaunchGlyph;
        FitLaunchCaption(LaunchButton.ActualWidth, LaunchLabel.ActualWidth);
    }

    private void LaunchButton_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        LaunchLabel.FontSize = LaunchGlyph.FontSize = width < 220 ? 16 : width < 280 ? 18 : 20;
        FitLaunchCaption(width, LaunchLabel.ActualWidth);
    }

    private void LaunchLabel_SizeChanged(object sender, SizeChangedEventArgs args) =>
        FitLaunchCaption(LaunchButton.ActualWidth, args.NewSize.Width);

    private void FitLaunchCaption(double width, double textWidth)
    {
        if (width <= 0) return;
        // A Viewbox measures its child at natural width. Hide the icon if
        // retaining it would shrink a localized action below 16 effective DIPs.
        // FocusFrost moves the button's 9-DIP padding into its presenter.
        double room = Math.Max(0, width - 2 * 9 -
            LaunchButton.BorderThickness.Left - LaunchButton.BorderThickness.Right - 2);
        LaunchWording.MaxWidth = room;
        double mark = LaunchGlyph.Width + LaunchGlyph.Margin.Right;
        bool withMark = LaunchGlyph.Glyph.Length > 0 && textWidth * 16 / LaunchLabel.FontSize <= room - mark;
        LaunchGlyph.Visibility = withMark ? Visibility.Visible : Visibility.Collapsed;
        LaunchCaption.MaxWidth = withMark ? room - mark : room;
    }

    private RepositoryVersion? BlockedLaunchVersion(string? repo, string requested)
    {
        if (string.IsNullOrEmpty(repo) || repo == CustomRepositoryId) return null;
        var record = ActiveRepositoryCatalog?.Find(repo);
        if (record is null) return null;
        string? target = string.IsNullOrEmpty(requested) ? LauncherRuntime.InstalledFor(repo)?.Version : requested;
        if (!string.IsNullOrEmpty(target))
            return record.Versions.FirstOrDefault(v => !v.IsLauncherCompatible &&
                string.Equals(v.Name, target, StringComparison.OrdinalIgnoreCase));
        return record.LatestCompatible is null ? record.Versions.FirstOrDefault(v => !v.IsLauncherCompatible) : null;
    }

    private void UpdateLaunchAvailability()
    {
        if (LaunchLabel is null || RepositoryPickerPanel is null)
            return;
        RefreshContinueSaveCard();
        // 启动流程进行中时按钮文案由加载态接管（「启动游戏中」），
        // 这里再刷一次会把「编译着色器」之类的中间态写回去，看起来像流程断了。
        if (_launchInFlight)
            return;

        if (BlockedLaunchVersion(SelectedRepository, RepositoryPickerPanel.SelectedVersion) is { } blocked)
        {
            LaunchButton.IsEnabled = false;
            LaunchLabel.Text = _text.Get("repositoryNeedsLauncherUpdate");
            SetLaunchSymbol(string.Empty);
            AutomationProperties.SetName(LaunchButton, blocked.LauncherRequirementLabel(_text.Language));
            return;
        }

        // 仅在当前动作需要游戏目录时把按钮切为「选择游戏目录」；无需游戏路径的端口或已配置独立仓库目录时的部署动作不被全局劫持。
        if (LaunchButtonNeedsGameDirectory())
        {
            LaunchButton.IsEnabled = true;
            LaunchLabel.Text = _text.Get("launchChooseGameDir");
            SetLaunchSymbol(FolderGlyph);
            AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
            return;
        }

        string? repo = SelectedRepository;
        var settings = LauncherRuntime.Settings;
        string labelKey;
        string? glyph = null;

        if (repo is null)
        {
            labelKey = "chooseRepository";
            glyph = "\uE8F1";
        }
        else if (repo == CustomRepositoryId)
        {
            labelKey = IsCustomExecutable(LauncherRuntime.Settings.Ui.CustomRepositoryExecutable) ? "launch" : "customRepositoryChoose";
            if (labelKey != "launch") glyph = FolderGlyph;
        }
        else
        {
            var installed = LauncherRuntime.InstalledFor(repo);
            string wanted = RepositoryPickerPanel.SelectedVersion;
            if (RepositoryInstallAction(installed, wanted) is { } installAction)
            {
                labelKey = installAction;
                glyph = DownloadGlyph;
            }
            else
            {
                string version = installed!.Version;
                bool supported = SupportsLaunchPrecompile(VersionFor(repo, version), LauncherRuntime.AdapterFor(repo),
                    settings, repo, version);
                bool ready = supported && ShadersReady(repo, version);
                labelKey = supported && settings.Precompile.OnLaunch && !ready ? "launchCompileShaders" : "launch";
                if (labelKey == "launchCompileShaders") glyph = FlashGlyph;
            }
        }

        LaunchButton.IsEnabled = true;
        LaunchLabel.Text = _text.Get(labelKey);
        bool running = GameSettingsSession.IsRunning && string.Equals(GameSettingsSession.Repo, repo, StringComparison.OrdinalIgnoreCase);
        SetLaunchSymbol(running && labelKey == "launch" ? "\uE7FC" : glyph);
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
    }

    // ---------------------------------------------------------------- 阶段计时

    /// <summary>开始一个阶段：记下起始时间，并起一个每秒刷新的秒表（不受端口日志频率影响）。</summary>
    private void StartStage(string caption)
    {
        ++_stageGeneration;
        _stageCaption = caption;
        _stageStartedAt = DateTime.UtcNow;
        ResetInlineLaunchStageProgress();
        _stageTimer ??= DispatcherQueue.CreateTimer();
        if (_stageTimer is not { } timer)
            return;
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick -= StageTick;
        timer.Tick += StageTick;
        if (!timer.IsRunning)
            timer.Start();
        // 主题加载页：先推一次起始文案（之后只在内容变化时推，避免重置标题扫光）。
        if (_launchLoadingScreenOpen)
            SetGameLaunchLoadingStatus(caption, null);
        else
            RenderStage();
    }

    /// <summary>阶段内的文案更新（不动起始时间）。</summary>
    private void UpdateStageCaption(string caption, double? percentage = null)
    {
        _stageCaption = caption;
        // 主题页沿用自己的加载进度，只有无主题进度卡显示当前阶段的实测比例。
        SetGameLaunchLoadingStatus(caption, _inlineLaunchLoading ? percentage : null);
    }

    private void StageTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => RenderStage();

    private void RenderStage()
    {
        if (_stageCaption.Length == 0)
            return;
        // 主题包的加载页每收到一次状态就重绘整块 DOM，标题上的扫光会被重置。
        // 所以走主题加载页时不逐秒推送（内容变化由 UpdateStageCaption 负责）；
        // 秒表只给启动器自己的内联加载态用。
        if (_launchLoadingScreenOpen)
            return;
        TimeSpan elapsed = DateTime.UtcNow - _stageStartedAt;
        if (_inlineLaunchLoading)
        {
            UpdateInlineLaunchProgress(_stageCaption, percentage: null, preservePercentWhenNull: true, elapsed: elapsed);
            return;
        }
        string text = $"{_stageCaption} · {(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2}";
        SetGameLaunchLoadingStatus(text, null);
    }

    private void StopStage()
    {
        ++_stageGeneration;
        _stageCaption = string.Empty;
        _stageTimer?.Stop();
    }
}
